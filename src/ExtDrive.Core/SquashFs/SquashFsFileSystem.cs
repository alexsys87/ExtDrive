using System.Buffers.Binary;
using System.Text;
using ExtDrive.Core.Compression;
using ExtDrive.Core.FileSystems;
using ExtDrive.Core.IO;

namespace ExtDrive.Core.SquashFs;

/// <summary>
/// Read-only SquashFS 4.0 (gzip, lzma, lzo, xz, lz4, zstd). Metadata is read on demand and cached,
/// so opening a large image on a slow card is quick.
/// </summary>
public sealed class SquashFsFileSystem : IFileSystem
{
    private const int MetadataSize = 8192;
    private const uint InvalidFragment = 0xFFFFFFFF;
    private const uint InvalidXattr = 0xFFFFFFFF;

    private readonly object _gate = new();
    private readonly IBlockDevice _device;
    private readonly bool _ownsDevice;
    private readonly IBlockDecoder _decoder;
    private readonly Dictionary<long, (byte[] Data, long Next)> _metaCache = [];
    private readonly Dictionary<string, Dictionary<string, ulong>> _dirCache = new(StringComparer.Ordinal);
    private readonly LinkedList<(long Position, byte[] Data)> _dataCache = new();
    private readonly uint[] _ids;
    private readonly ulong[] _fragmentBlocks;
    private readonly Dictionary<uint, (long Start, uint Size)> _fragments = [];
    private readonly ulong _rootRef;
    private readonly long _inodeTable;
    private readonly long _dirTable;
    private readonly long _fragTable;
    private readonly uint _fragCount;
    private readonly long _xattrIdTable;
    private (long Ref, uint Count)[]? _xattrIds;
    private long _xattrKv;
    private bool _disposed;

    private SquashFsFileSystem(IBlockDevice device, bool ownsDevice)
    {
        _device = device;
        _ownsDevice = ownsDevice;
        byte[] sb = device.ReadBytes(0, 96);
        if (BinaryPrimitives.ReadUInt32LittleEndian(sb) != 0x73717368)
        {
            throw new FsException(FsError.Corrupt, "No SquashFS superblock found.");
        }

        if (BinaryPrimitives.ReadUInt16LittleEndian(sb.AsSpan(28)) != 4)
        {
            throw new FsException(FsError.NotSupported, "Only SquashFS 4.x is supported.");
        }

        BlockSize = (int)BinaryPrimitives.ReadUInt32LittleEndian(sb.AsSpan(12));
        if (BlockSize < 4096 || BlockSize > (1 << 20) || (BlockSize & (BlockSize - 1)) != 0)
        {
            throw new FsException(FsError.Corrupt, $"Invalid SquashFS block size {BlockSize}.");
        }

        InodeCount = BinaryPrimitives.ReadUInt32LittleEndian(sb.AsSpan(4));
        Created = DateTime.UnixEpoch.AddSeconds(BinaryPrimitives.ReadUInt32LittleEndian(sb.AsSpan(8)));
        _fragCount = BinaryPrimitives.ReadUInt32LittleEndian(sb.AsSpan(16));
        int compressor = BinaryPrimitives.ReadUInt16LittleEndian(sb.AsSpan(20));
        int idCount = BinaryPrimitives.ReadUInt16LittleEndian(sb.AsSpan(26));
        _rootRef = BinaryPrimitives.ReadUInt64LittleEndian(sb.AsSpan(32));
        BytesUsed = (long)BinaryPrimitives.ReadUInt64LittleEndian(sb.AsSpan(40));
        long idTable = (long)BinaryPrimitives.ReadUInt64LittleEndian(sb.AsSpan(48));
        _inodeTable = (long)BinaryPrimitives.ReadUInt64LittleEndian(sb.AsSpan(64));
        _dirTable = (long)BinaryPrimitives.ReadUInt64LittleEndian(sb.AsSpan(72));
        _fragTable = (long)BinaryPrimitives.ReadUInt64LittleEndian(sb.AsSpan(80));
        _xattrIdTable = (long)BinaryPrimitives.ReadUInt64LittleEndian(sb.AsSpan(56));
        int flags = BinaryPrimitives.ReadUInt16LittleEndian(sb.AsSpan(24));
        if (BytesUsed > device.Length)
        {
            throw new FsException(FsError.Corrupt, $"The SquashFS image is truncated ({BytesUsed} bytes expected, {device.Length} available).");
        }

        Compression = FsProbe.SquashCompressionName(compressor);
        _decoder = compressor switch
        {
            1 => new ZlibDecoder(),
            2 => new LzmaAloneDecoder(),
            3 => new LzoDecoder(),
            4 => new XzDecoder(),
            5 => new Lz4Decoder(),
            6 => new ZstdDecoder(),
            _ => throw new FsException(FsError.NotSupported, $"Unknown SquashFS compressor {compressor}."),
        };

        Settings = ReadSettings(compressor, flags, BinaryPrimitives.ReadUInt32LittleEndian(sb.AsSpan(8)));
        _ids = ReadIdTable(idTable, idCount);
        _fragmentBlocks = _fragCount == 0 || _fragTable < 0 || (ulong)_fragTable == ulong.MaxValue
            ? Array.Empty<ulong>()
            : ReadLookupTable(_fragTable, (int)((_fragCount * 16L + MetadataSize - 1) / MetadataSize));
    }

    public static SquashFsFileSystem Open(IBlockDevice device, bool ownsDevice = false)
    {
        try
        {
            return new SquashFsFileSystem(device, ownsDevice);
        }
        catch (Exception ex) when (ex is ArgumentException or IndexOutOfRangeException or OverflowException)
        {
            throw new FsException(FsError.Corrupt, "Corrupt SquashFS image: " + ex.Message, ex);
        }
    }

    public FsKind Kind => FsKind.SquashFs;

    public string Label => string.Empty;

    public bool IsReadOnly => true;

    public long TotalBytes => BytesUsed;

    public long FreeBytes => 0;

    public int BlockSize { get; }

    public long BytesUsed { get; }

    public uint InodeCount { get; }

    public DateTime Created { get; }

    public string Compression { get; }

    /// <summary>How the image was made: compressor and its options, block size, flags (to rebuild it alike).</summary>
    public SquashFsSettings Settings { get; }

    private SquashFsSettings ReadSettings(int compressor, int flags, uint mkfsTime)
    {
        var settings = new SquashFsSettings
        {
            Compressor = (SquashFsCompressor)compressor,
            BlockSize = BlockSize,
            Flags = flags,
            MkfsTime = mkfsTime,
        };
        if ((flags & SquashFsSettings.FlagCompressorOptions) == 0 || _device.Length < 96 + 2 + 8)
        {
            return settings;
        }

        // Compressor options: one uncompressed metadata block right after the superblock.
        byte[] raw = _device.ReadBytes(96, 2 + 8);
        int length = BinaryPrimitives.ReadUInt16LittleEndian(raw) & 0x7FFF;
        var o = raw.AsSpan(2);
        uint first = BinaryPrimitives.ReadUInt32LittleEndian(o);
        uint second = length >= 8 ? BinaryPrimitives.ReadUInt32LittleEndian(o[4..]) : 0;
        return settings.Compressor switch
        {
            SquashFsCompressor.Gzip => settings with { GzipLevel = (int)Math.Clamp(first, 1, 9) },
            SquashFsCompressor.Xz => settings with { XzDictionarySize = (int)first, XzFilters = SquashFsSettings.XzFiltersFromFlags(second) },
            SquashFsCompressor.Zstd => settings with { ZstdLevel = (int)Math.Clamp(first, 1, 22) },
            _ => settings,
        };
    }

    /// <summary>Extended attributes of a path ("user.x", "security.selinux"...); empty when there are none.</summary>
    public IReadOnlyList<KeyValuePair<string, byte[]>> ReadXattrs(string path)
    {
        path = FsPath.Normalize(path);
        return Guard<IReadOnlyList<KeyValuePair<string, byte[]>>>(() =>
        {
            var inode = Resolve(path, out _) ?? throw new FsException(FsError.NotFound, $"{path}: not found");
            return inode.Xattr == InvalidXattr ? [] : XattrList(inode.Xattr);
        });
    }

    private List<KeyValuePair<string, byte[]>> XattrList(uint index)
    {
        if (_xattrIds is null)
        {
            if (_xattrIdTable < 0 || (ulong)_xattrIdTable == ulong.MaxValue || _xattrIdTable + 16 > _device.Length)
            {
                throw new FsException(FsError.Corrupt, "The SquashFS image has no extended attribute table.");
            }

            byte[] header = _device.ReadBytes(_xattrIdTable, 16);
            _xattrKv = (long)BinaryPrimitives.ReadUInt64LittleEndian(header);
            uint count = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(8));
            if (count > 1 << 24)
            {
                throw new FsException(FsError.Corrupt, "Corrupt SquashFS extended attribute table.");
            }

            int blocks = (int)((count * 16L + MetadataSize - 1) / MetadataSize);
            ulong[] pointers = ReadLookupTable(_xattrIdTable + 16, blocks);
            var ids = new (long, uint)[count];
            for (int i = 0; i < count; i++)
            {
                int b = i / 512;
                byte[] e = ReadMetadata((long)pointers[b], (i % 512) * 16, 16);
                ids[i] = ((long)BinaryPrimitives.ReadUInt64LittleEndian(e), BinaryPrimitives.ReadUInt32LittleEndian(e.AsSpan(8)));
            }

            _xattrIds = ids;
        }

        if (index >= _xattrIds.Length)
        {
            throw new FsException(FsError.Corrupt, $"Invalid SquashFS extended attribute index {index}.");
        }

        var (reference, entries) = _xattrIds[index];
        long block = _xattrKv + (reference >> 16);
        int offset = (int)(reference & 0xFFFF);
        var result = new List<KeyValuePair<string, byte[]>>((int)Math.Min(entries, 64));
        for (uint i = 0; i < entries; i++)
        {
            byte[] h = ReadMetadata(ref block, ref offset, 4);
            int type = BinaryPrimitives.ReadUInt16LittleEndian(h);
            int nameSize = BinaryPrimitives.ReadUInt16LittleEndian(h.AsSpan(2));
            string name = Encoding.UTF8.GetString(ReadMetadata(ref block, ref offset, nameSize));
            int valueSize = (int)BinaryPrimitives.ReadUInt32LittleEndian(ReadMetadata(ref block, ref offset, 4));
            if (valueSize is < 0 or > 1 << 24)
            {
                throw new FsException(FsError.Corrupt, "Corrupt SquashFS extended attribute.");
            }

            byte[] value = ReadMetadata(ref block, ref offset, valueSize);
            if ((type & 0x100) != 0)
            {
                // Out of line: the value is a reference to the real value (size + bytes) elsewhere in the table.
                ulong valueRef = BinaryPrimitives.ReadUInt64LittleEndian(value);
                long vBlock = _xattrKv + (long)(valueRef >> 16);
                int vOffset = (int)(valueRef & 0xFFFF);
                int size = (int)BinaryPrimitives.ReadUInt32LittleEndian(ReadMetadata(ref vBlock, ref vOffset, 4));
                if (size is < 0 or > 1 << 24)
                {
                    throw new FsException(FsError.Corrupt, "Corrupt SquashFS extended attribute.");
                }

                value = ReadMetadata(ref vBlock, ref vOffset, size);
            }

            string prefix = (type & 0xFF) switch
            {
                0 => "user.",
                1 => "trusted.",
                2 => "security.",
                _ => throw new FsException(FsError.Corrupt, $"Unknown SquashFS extended attribute type {type}."),
            };
            result.Add(new(prefix + name, value));
        }

        return result;
    }

    // ------------------------------------------------------------------ low level

    private byte[] Decompress(ReadOnlySpan<byte> src, int maxSize)
    {
        byte[] dst = new byte[maxSize];
        int n;
        try
        {
            n = _decoder.Decompress(src, dst);
        }
        catch (Exception ex) when (ex is not FsException and (IndexOutOfRangeException or ArgumentException or InvalidDataException))
        {
            throw new FsException(FsError.Corrupt, $"Corrupt {Compression} data.", ex);
        }

        return n == maxSize ? dst : dst.AsSpan(0, n).ToArray();
    }

    /// <summary>The metadata block at an absolute position: its data and the position of the next block.</summary>
    private (byte[] Data, long Next) MetadataBlock(long position)
    {
        if (_metaCache.TryGetValue(position, out var cached))
        {
            return cached;
        }

        byte[] header = _device.ReadBytes(position, 2);
        int word = BinaryPrimitives.ReadUInt16LittleEndian(header);
        int size = word & 0x7FFF;
        if (size == 0 || size > MetadataSize)
        {
            throw new FsException(FsError.Corrupt, $"Corrupt SquashFS metadata block at {position}.");
        }

        byte[] raw = _device.ReadBytes(position + 2, size);
        byte[] data = (word & 0x8000) != 0 ? raw : Decompress(raw, MetadataSize);
        var block = (data, position + 2 + size);
        if (_metaCache.Count > 4096)
        {
            _metaCache.Clear();
        }

        _metaCache[position] = block;
        return block;
    }

    /// <summary>Reads <paramref name="count"/> bytes of a metadata stream starting at block <paramref name="block"/>, byte <paramref name="offset"/>.</summary>
    private byte[] ReadMetadata(long block, int offset, int count) => ReadMetadata(ref block, ref offset, count);

    private byte[] ReadMetadata(ref long block, ref int offset, int count)
    {
        byte[] result = new byte[count];
        int done = 0;
        while (done < count)
        {
            var (data, next) = MetadataBlock(block);
            if (offset >= data.Length)
            {
                offset -= data.Length;
                block = next;
                continue;
            }

            int n = Math.Min(count - done, data.Length - offset);
            data.AsSpan(offset, n).CopyTo(result.AsSpan(done));
            done += n;
            offset += n;
            if (offset >= data.Length)
            {
                offset = 0;
                block = next;
            }
        }

        return result;
    }

    private ulong[] ReadLookupTable(long position, int entries)
    {
        byte[] raw = _device.ReadBytes(position, entries * 8);
        var result = new ulong[entries];
        for (int i = 0; i < entries; i++)
        {
            result[i] = BinaryPrimitives.ReadUInt64LittleEndian(raw.AsSpan(i * 8));
        }

        return result;
    }

    private uint[] ReadIdTable(long position, int count)
    {
        if (count == 0)
        {
            return [];
        }

        int blocks = (count * 4 + MetadataSize - 1) / MetadataSize;
        ulong[] pointers = ReadLookupTable(position, blocks);
        var ids = new uint[count];
        for (int b = 0; b < blocks; b++)
        {
            int inBlock = Math.Min(count - (b * 2048), 2048);
            byte[] data = ReadMetadata((long)pointers[b], 0, inBlock * 4);
            for (int i = 0; i < inBlock; i++)
            {
                ids[(b * 2048) + i] = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(i * 4));
            }
        }

        return ids;
    }

    private (long Start, uint Size) Fragment(uint index)
    {
        if (_fragments.TryGetValue(index, out var f))
        {
            return f;
        }

        if (index >= _fragCount)
        {
            throw new FsException(FsError.Corrupt, $"Invalid SquashFS fragment {index}.");
        }

        int block = (int)(index / 512);
        int offset = (int)(index % 512) * 16;
        byte[] e = ReadMetadata((long)_fragmentBlocks[block], offset, 16);
        f = ((long)BinaryPrimitives.ReadUInt64LittleEndian(e), BinaryPrimitives.ReadUInt32LittleEndian(e.AsSpan(8)));
        _fragments[index] = f;
        return f;
    }

    /// <summary>A data block or fragment block, decompressed (with a small cache).</summary>
    private byte[] DataBlock(long position, uint sizeField)
    {
        for (var node = _dataCache.First; node is not null; node = node.Next)
        {
            if (node.Value.Position == position)
            {
                _dataCache.Remove(node);
                _dataCache.AddFirst(node);
                return node.Value.Data;
            }
        }

        int size = (int)(sizeField & 0xFFFFFF);
        if (size > BlockSize + 64 || position + size > _device.Length)
        {
            throw new FsException(FsError.Corrupt, $"Corrupt SquashFS data block at {position}.");
        }

        byte[] raw = _device.ReadBytes(position, size);
        byte[] data = (sizeField & 0x1000000) != 0 ? raw : Decompress(raw, BlockSize);
        _dataCache.AddFirst((position, data));
        while (_dataCache.Count > 16)
        {
            _dataCache.RemoveLast();
        }

        return data;
    }

    // ------------------------------------------------------------------ inodes

    private sealed class Inode
    {
        public int Type;
        public uint Mode;
        public uint Uid;
        public uint Gid;
        public uint MTime;
        public uint Number;
        public uint Links = 1;
        public long Size;

        // directory
        public long DirBlock;
        public int DirOffset;
        public int DirSize;

        // file
        public long BlocksStart;
        public uint FragIndex = InvalidFragment;
        public int FragOffset;
        public uint[] BlockSizes = [];

        // symlink, device
        public string Target = string.Empty;
        public uint Device;
        public uint Xattr = InvalidXattr;

        public FsEntryType EntryType => Type switch
        {
            1 or 8 => FsEntryType.Directory,
            2 or 9 => FsEntryType.File,
            3 or 10 => FsEntryType.Symlink,
            4 or 11 => FsEntryType.BlockDevice,
            5 or 12 => FsEntryType.CharDevice,
            6 or 13 => FsEntryType.Fifo,
            7 or 14 => FsEntryType.Socket,
            _ => FsEntryType.Unknown,
        };
    }

    private uint Id(int index) => index < _ids.Length ? _ids[index] : 0;

    private Inode ReadInode(ulong reference)
    {
        long block = _inodeTable + (long)(reference >> 16);
        int offset = (int)(reference & 0xFFFF);
        byte[] h = ReadMetadata(ref block, ref offset, 16);
        var inode = new Inode
        {
            Type = BinaryPrimitives.ReadUInt16LittleEndian(h),
            Mode = BinaryPrimitives.ReadUInt16LittleEndian(h.AsSpan(2)) & 0xFFFu,
            Uid = Id(BinaryPrimitives.ReadUInt16LittleEndian(h.AsSpan(4))),
            Gid = Id(BinaryPrimitives.ReadUInt16LittleEndian(h.AsSpan(6))),
            MTime = BinaryPrimitives.ReadUInt32LittleEndian(h.AsSpan(8)),
            Number = BinaryPrimitives.ReadUInt32LittleEndian(h.AsSpan(12)),
        };

        switch (inode.Type)
        {
            case 1:
            {
                byte[] d = ReadMetadata(ref block, ref offset, 16);
                inode.DirBlock = BinaryPrimitives.ReadUInt32LittleEndian(d);
                inode.Links = BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(4));
                inode.DirSize = BinaryPrimitives.ReadUInt16LittleEndian(d.AsSpan(8));
                inode.DirOffset = BinaryPrimitives.ReadUInt16LittleEndian(d.AsSpan(10));
                break;
            }

            case 8:
            {
                byte[] d = ReadMetadata(ref block, ref offset, 24);
                inode.Links = BinaryPrimitives.ReadUInt32LittleEndian(d);
                inode.DirSize = (int)BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(4));
                inode.DirBlock = BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(8));
                inode.DirOffset = BinaryPrimitives.ReadUInt16LittleEndian(d.AsSpan(18));
                inode.Xattr = BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(20));
                break;
            }

            case 2:
            {
                byte[] d = ReadMetadata(ref block, ref offset, 16);
                inode.BlocksStart = BinaryPrimitives.ReadUInt32LittleEndian(d);
                inode.FragIndex = BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(4));
                inode.FragOffset = (int)BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(8));
                inode.Size = BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(12));
                inode.BlockSizes = ReadBlockList(ref block, ref offset, inode);
                break;
            }

            case 9:
            {
                byte[] d = ReadMetadata(ref block, ref offset, 40);
                inode.BlocksStart = (long)BinaryPrimitives.ReadUInt64LittleEndian(d);
                inode.Size = (long)BinaryPrimitives.ReadUInt64LittleEndian(d.AsSpan(8));
                inode.Links = BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(24));
                inode.FragIndex = BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(28));
                inode.FragOffset = (int)BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(32));
                inode.Xattr = BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(36));
                inode.BlockSizes = ReadBlockList(ref block, ref offset, inode);
                break;
            }

            case 3:
            case 10:
            {
                byte[] d = ReadMetadata(ref block, ref offset, 8);
                inode.Links = BinaryPrimitives.ReadUInt32LittleEndian(d);
                int length = (int)BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(4));
                if (length is < 0 or > 65536)
                {
                    throw new FsException(FsError.Corrupt, "Corrupt SquashFS symlink inode.");
                }

                inode.Target = Encoding.UTF8.GetString(ReadMetadata(ref block, ref offset, length));
                inode.Size = length;
                if (inode.Type == 10)
                {
                    inode.Xattr = BinaryPrimitives.ReadUInt32LittleEndian(ReadMetadata(ref block, ref offset, 4));
                }

                break;
            }

            case 4:
            case 5:
            case 11:
            case 12:
            {
                byte[] d = ReadMetadata(ref block, ref offset, inode.Type >= 11 ? 12 : 8);
                inode.Links = BinaryPrimitives.ReadUInt32LittleEndian(d);
                inode.Device = BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(4));
                if (inode.Type >= 11)
                {
                    inode.Xattr = BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(8));
                }

                break;
            }

            case 6:
            case 7:
            case 13:
            case 14:
            {
                byte[] d = ReadMetadata(ref block, ref offset, inode.Type >= 13 ? 8 : 4);
                inode.Links = BinaryPrimitives.ReadUInt32LittleEndian(d);
                if (inode.Type >= 13)
                {
                    inode.Xattr = BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(4));
                }

                break;
            }

            default:
                throw new FsException(FsError.Corrupt, $"Unknown SquashFS inode type {inode.Type}.");
        }

        return inode;
    }

    private uint[] ReadBlockList(ref long block, ref int offset, Inode inode)
    {
        long count = inode.FragIndex == InvalidFragment
            ? (inode.Size + BlockSize - 1) / BlockSize
            : inode.Size / BlockSize;
        if (count < 0 || count > int.MaxValue / 4)
        {
            throw new FsException(FsError.Corrupt, "Corrupt SquashFS file inode.");
        }

        byte[] raw = ReadMetadata(ref block, ref offset, (int)count * 4);
        var sizes = new uint[count];
        for (int i = 0; i < count; i++)
        {
            sizes[i] = BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(i * 4));
        }

        return sizes;
    }

    /// <summary>Name → inode reference of the entries of a directory inode.</summary>
    private Dictionary<string, ulong> ReadDirectory(Inode dir)
    {
        var result = new Dictionary<string, ulong>(StringComparer.Ordinal);
        int remaining = dir.DirSize - 3;
        if (remaining <= 0)
        {
            return result;
        }

        long block = _dirTable + dir.DirBlock;
        int offset = dir.DirOffset;
        while (remaining >= 12)
        {
            byte[] h = ReadMetadata(ref block, ref offset, 12);
            remaining -= 12;
            int count = (int)BinaryPrimitives.ReadUInt32LittleEndian(h) + 1;
            uint start = BinaryPrimitives.ReadUInt32LittleEndian(h.AsSpan(4));
            if (count > 256)
            {
                throw new FsException(FsError.Corrupt, "Corrupt SquashFS directory.");
            }

            for (int i = 0; i < count && remaining >= 8; i++)
            {
                byte[] e = ReadMetadata(ref block, ref offset, 8);
                int inodeOffset = BinaryPrimitives.ReadUInt16LittleEndian(e);
                int nameSize = BinaryPrimitives.ReadUInt16LittleEndian(e.AsSpan(6)) + 1;
                string name = Encoding.UTF8.GetString(ReadMetadata(ref block, ref offset, nameSize));
                remaining -= 8 + nameSize;
                result[name] = ((ulong)start << 16) | (uint)inodeOffset;
            }
        }

        return result;
    }

    private Dictionary<string, ulong> Children(string path, Inode dir)
    {
        if (!_dirCache.TryGetValue(path, out var children))
        {
            children = ReadDirectory(dir);
            if (_dirCache.Count > 2048)
            {
                _dirCache.Clear();
            }

            _dirCache[path] = children;
        }

        return children;
    }

    private Inode? Resolve(string path, out ulong reference)
    {
        reference = _rootRef;
        var inode = ReadInode(_rootRef);
        string current = FsPath.Root;
        foreach (var part in FsPath.Normalize(path).Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (inode.EntryType != FsEntryType.Directory)
            {
                return null;
            }

            if (!Children(current, inode).TryGetValue(part, out reference))
            {
                return null;
            }

            inode = ReadInode(reference);
            current = FsPath.Combine(current, part);
        }

        return inode;
    }

    private static FsEntry ToEntry(string path, Inode inode)
    {
        var mtime = DateTime.UnixEpoch.AddSeconds(inode.MTime);
        return new FsEntry
        {
            Name = path == FsPath.Root ? string.Empty : FsPath.GetName(path),
            Path = path,
            Type = inode.EntryType,
            Size = inode.EntryType == FsEntryType.Directory ? 0 : inode.Size,
            Mode = inode.Mode,
            Uid = inode.Uid,
            Gid = inode.Gid,
            ModifiedUtc = mtime,
            AccessedUtc = mtime,
            ChangedUtc = mtime,
            Inode = inode.Number,
            Links = inode.Links,
            Device = inode.Device,
        };
    }

    private T Guard<T>(Func<T> action)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            try
            {
                return action();
            }
            catch (Exception ex) when (ex is ArgumentException or IndexOutOfRangeException or OverflowException or EndOfStreamException)
            {
                throw new FsException(FsError.Corrupt, "Corrupt SquashFS image: " + ex.Message, ex);
            }
        }
    }

    // ------------------------------------------------------------------ IFileSystem

    public FsEntry Stat(string path) => TryStat(path) ?? throw new FsException(FsError.NotFound, $"{path}: not found");

    public FsEntry? TryStat(string path)
    {
        path = FsPath.Normalize(path);
        return Guard(() => Resolve(path, out _) is { } inode ? ToEntry(path, inode) : null);
    }

    public IReadOnlyList<FsEntry> List(string path)
    {
        path = FsPath.Normalize(path);
        return Guard<IReadOnlyList<FsEntry>>(() =>
        {
            var dir = Resolve(path, out _) ?? throw new FsException(FsError.NotFound, $"{path}: not found");
            if (dir.EntryType != FsEntryType.Directory)
            {
                throw new FsException(FsError.NotDirectory, $"{path}: not a directory");
            }

            var result = new List<FsEntry>();
            foreach (var (name, reference) in Children(path, dir))
            {
                result.Add(ToEntry(FsPath.Combine(path, name), ReadInode(reference)));
            }

            return result;
        });
    }

    public IFileHandle Open(string path, FileOpenMode mode)
    {
        if (mode != FileOpenMode.Read)
        {
            throw ReadOnlyError();
        }

        path = FsPath.Normalize(path);
        return Guard<IFileHandle>(() =>
        {
            var inode = Resolve(path, out _) ?? throw new FsException(FsError.NotFound, $"{path}: not found");
            return inode.EntryType switch
            {
                FsEntryType.File => new SquashFileHandle(this, path, inode),
                FsEntryType.Directory => throw new FsException(FsError.IsDirectory, $"{path}: is a directory"),
                _ => throw new FsException(FsError.NotSupported, $"{path}: not a regular file"),
            };
        });
    }

    public string ReadLink(string path)
    {
        path = FsPath.Normalize(path);
        return Guard(() =>
        {
            var inode = Resolve(path, out _) ?? throw new FsException(FsError.NotFound, $"{path}: not found");
            return inode.EntryType == FsEntryType.Symlink
                ? inode.Target
                : throw new FsException(FsError.InvalidName, $"{path}: not a symbolic link");
        });
    }

    private static FsException ReadOnlyError() => new(FsError.ReadOnly, "SquashFS is a read-only file system.");

    public void CreateDirectory(string path) => throw ReadOnlyError();

    public void DeleteFile(string path) => throw ReadOnlyError();

    public void DeleteDirectory(string path, bool recursive) => throw ReadOnlyError();

    public void Rename(string source, string destination) => throw ReadOnlyError();

    public void CreateSymlink(string path, string target) => throw ReadOnlyError();

    public void SetMode(string path, uint mode) => throw ReadOnlyError();

    public void SetOwner(string path, uint uid, uint gid) => throw ReadOnlyError();

    public void SetTimes(string path, DateTime? accessedUtc, DateTime? modifiedUtc) => throw ReadOnlyError();

    public void Flush()
    {
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            (_decoder as IDisposable)?.Dispose();
            if (_ownsDevice)
            {
                _device.Dispose();
            }
        }
    }

    /// <summary>Reads file contents: full blocks, then the tail from a fragment.</summary>
    private int ReadFile(Inode inode, long[] blockPositions, long offset, Span<byte> buffer)
    {
        if (offset >= inode.Size)
        {
            return 0;
        }

        int total = 0;
        while (total < buffer.Length && offset < inode.Size)
        {
            long index = offset / BlockSize;
            int inBlock = (int)(offset % BlockSize);
            int chunkSize = (int)Math.Min(BlockSize, inode.Size - (index * BlockSize));
            int n = Math.Min(buffer.Length - total, chunkSize - inBlock);
            var dst = buffer.Slice(total, n);
            if (index < inode.BlockSizes.Length)
            {
                uint sizeField = inode.BlockSizes[index];
                if ((sizeField & 0xFFFFFF) == 0)
                {
                    dst.Clear(); // sparse block
                }
                else
                {
                    byte[] data = DataBlock(blockPositions[index], sizeField);
                    CopyFrom(data, inBlock, dst);
                }
            }
            else
            {
                if (inode.FragIndex == InvalidFragment)
                {
                    throw new FsException(FsError.Corrupt, "Corrupt SquashFS file: missing blocks.");
                }

                var (start, size) = Fragment(inode.FragIndex);
                byte[] data = DataBlock(start, size);
                CopyFrom(data, inode.FragOffset + inBlock, dst);
            }

            total += n;
            offset += n;
        }

        return total;
    }

    private static void CopyFrom(byte[] data, int start, Span<byte> dst)
    {
        int available = Math.Max(0, Math.Min(dst.Length, data.Length - start));
        if (available < dst.Length)
        {
            throw new FsException(FsError.Corrupt, "Corrupt SquashFS file: a block is shorter than expected.");
        }

        data.AsSpan(start, available).CopyTo(dst);
    }

    private sealed class SquashFileHandle : IFileHandle
    {
        private readonly SquashFsFileSystem _fs;
        private readonly Inode _inode;
        private readonly long[] _positions;

        public SquashFileHandle(SquashFsFileSystem fs, string path, Inode inode)
        {
            _fs = fs;
            _inode = inode;
            Path = path;
            _positions = new long[inode.BlockSizes.Length];
            long position = inode.BlocksStart;
            for (int i = 0; i < _positions.Length; i++)
            {
                _positions[i] = position;
                position += inode.BlockSizes[i] & 0xFFFFFF;
            }
        }

        public string Path { get; }

        public long Length => _inode.Size;

        public bool CanWrite => false;

        public int Read(long offset, Span<byte> buffer)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(offset);

            lock (_fs._gate)
            {
                ObjectDisposedException.ThrowIf(_fs._disposed, _fs);
                try
                {
                    return _fs.ReadFile(_inode, _positions, offset, buffer);
                }
                catch (Exception ex) when (ex is ArgumentException or IndexOutOfRangeException or OverflowException or EndOfStreamException)
                {
                    throw new FsException(FsError.Corrupt, "Corrupt SquashFS image: " + ex.Message, ex);
                }
            }
        }

        public void Write(long offset, ReadOnlySpan<byte> data) => throw ReadOnlyError();

        public void SetLength(long length) => throw ReadOnlyError();

        public void Dispose()
        {
        }
    }
}
