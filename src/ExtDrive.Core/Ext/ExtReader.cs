using System.Buffers.Binary;
using System.Text;
using ExtDrive.Core.FileSystems;
using ExtDrive.Core.IO;

namespace ExtDrive.Core.Ext;

/// <summary>
/// Read-only ext2/ext3/ext4 in C#, for the file systems lwext4 does not open: <c>inline_data</c>, <c>casefold</c>,
/// <c>large_dir</c>, <c>ea_inode</c> (see <see cref="ExtSuperblock.ManagedReadIncompat"/>). Adapted from the ext
/// reader of FsForge (github.com/alexsys87/FsForge).
/// <para>
/// Paths are resolved and directories read on demand; metadata blocks are cached, file data is read straight from
/// the device. A journal left by an unsafe removal is replayed in memory: the files are shown as they are after
/// recovery, nothing is written to the device (e2fsck on the Check page writes the recovery to the card).
/// </para>
/// </summary>
public sealed class ExtReader : IFileSystem
{
    private const long SuperblockOffset = 1024;
    private const uint RootInode = 2;

    private const uint CompatHasJournal = 0x4;
    private const uint IncompatMetaBg = 0x10;
    private const uint Incompat64Bit = 0x80;
    private const uint RoSparseSuper = 0x1;

    private const uint FlagExtents = 0x80000;
    private const uint FlagInlineData = 0x10000000;
    private const uint FlagCasefold = 0x40000000;
    private const ushort ExtentMagic = 0xF30A;
    private const uint XattrMagic = 0xEA020000;

    private const int MaxCachedBlocks = 4096;

    private static readonly byte[] JournalMagicBytes = [0xC0, 0x3B, 0x39, 0x98];
    private const int MaxCachedDirectories = 512;

    private readonly object _gate = new();
    private readonly IBlockDevice _device;
    private readonly bool _ownsDevice;
    private readonly Dictionary<long, byte[]> _blockCache = [];
    private readonly Dictionary<uint, DirectoryContent> _dirCache = [];
    private readonly List<string> _warnings = [];

    // Journal replayed in memory: sorted file system blocks and the device offsets of their journal copies.
    private long[] _replayBlocks = [];
    private long[] _replayOffsets = [];
    private bool[] _replayEscaped = [];

    private int _blockSize;
    private long _blocksCount;
    private uint _inodesCount;
    private uint _inodesPerGroup;
    private int _inodeSize;
    private long[] _inodeTables = [];
    private uint _journalInode;
    private long _freeBlocks;
    private bool _disposed;

    private ExtReader(IBlockDevice device, bool ownsDevice, ExtSuperblock superblock)
    {
        _device = device;
        _ownsDevice = ownsDevice;
        Superblock = superblock;
        Kind = superblock.Kind;
        Label = superblock.VolumeName;
    }

    public FsKind Kind { get; private set; }

    public string Label { get; private set; }

    public bool IsReadOnly => true;

    public long TotalBytes => _blocksCount * _blockSize;

    public long FreeBytes => _freeBlocks * _blockSize;

    public int BlockSize => _blockSize;

    /// <summary>The superblock as it was before opening (before an in-memory journal replay).</summary>
    public ExtSuperblock Superblock { get; }

    /// <summary>The journal of an unsafe removal was replayed in memory; the device is unchanged.</summary>
    public bool JournalReplayed { get; private set; }

    /// <summary>The journal needs replaying but could not be replayed: recent changes may be missing.</summary>
    public bool JournalPending { get; private set; }

    /// <summary>Committed journal transactions applied by the in-memory replay.</summary>
    public int ReplayedTransactions { get; private set; }

    /// <summary>Problems found while opening (journal, damaged metadata).</summary>
    public IReadOnlyList<string> Warnings => _warnings;

    /// <summary>Opens the file system read-only. The device is never written.</summary>
    public static ExtReader Open(IBlockDevice device, bool ownsDevice = false)
    {
        var raw = device.ReadBytesClamped(SuperblockOffset, 1024);
        var sb = ExtSuperblock.Parse(raw) ?? throw new FsException(FsError.Corrupt, "No ext2/ext3/ext4 superblock found.");
        if (!sb.CanOpen)
        {
            throw new FsException(FsError.NotSupported,
                "The file system uses features ExtDrive does not support: " + string.Join(", ", sb.UnsupportedFeatures));
        }

        var reader = new ExtReader(device, ownsDevice, sb);
        try
        {
            reader.ReadGeometry(raw);
            if (sb.NeedsRecovery)
            {
                reader.ReplayJournal(raw);
            }

            return reader;
        }
        catch (Exception ex) when (ex is ArgumentException or IndexOutOfRangeException or OverflowException or EndOfStreamException)
        {
            reader.Dispose();
            throw new FsException(FsError.Corrupt, "Corrupt ext file system: " + ex.Message, ex);
        }
        catch
        {
            reader.Dispose();
            throw;
        }
    }

    // ------------------------------------------------------------------ superblock and group descriptors

    private void ReadGeometry(byte[] sb)
    {
        var parsed = ExtSuperblock.Parse(sb) ?? throw new FsException(FsError.Corrupt, "No ext2/ext3/ext4 superblock found.");
        uint incompat = U32(sb, 0x60);
        uint roCompat = U32(sb, 0x64);
        bool is64 = (incompat & Incompat64Bit) != 0;

        _blockSize = parsed.BlockSize;
        _blocksCount = U32(sb, 0x04);
        if (is64)
        {
            _blocksCount |= (long)U32(sb, 0x150) << 32;
        }

        _inodesCount = U32(sb, 0x00);
        uint firstDataBlock = U32(sb, 0x14);
        uint blocksPerGroup = U32(sb, 0x20);
        _inodesPerGroup = U32(sb, 0x28);
        _inodeSize = U32(sb, 0x4C) >= 1 ? U16(sb, 0x58) : 128;
        int descSize = is64 ? Math.Max(32, (int)U16(sb, 0xFE)) : 32;
        uint firstMetaBg = U32(sb, 0x104);

        if (blocksPerGroup == 0 || _inodesPerGroup == 0 || _inodeSize < 128 || _inodeSize > _blockSize
            || (_inodeSize & (_inodeSize - 1)) != 0 || descSize > _blockSize || _blocksCount <= firstDataBlock)
        {
            throw new FsException("Corrupt ext superblock: invalid geometry.");
        }

        long groups = (_blocksCount - firstDataBlock + blocksPerGroup - 1) / blocksPerGroup;
        if (groups <= 0 || groups > 1 << 24 || (long)_inodesCount > groups * _inodesPerGroup)
        {
            throw new FsException("Corrupt ext superblock: invalid group count.");
        }

        var tables = new long[groups];
        int perBlock = _blockSize / descSize;
        bool metaBg = (incompat & IncompatMetaBg) != 0;
        bool sparseSuper = (roCompat & RoSparseSuper) != 0;
        long free = 0;
        byte[]? buf = null;
        long loaded = -1;
        for (long g = 0; g < groups; g++)
        {
            long n = g / perBlock;
            if (n != loaded)
            {
                long block;
                if (!metaBg || n < firstMetaBg)
                {
                    block = firstDataBlock + 1 + n;
                }
                else
                {
                    long bg = perBlock * n;
                    block = firstDataBlock + (bg * blocksPerGroup) + (GroupHasSuper(bg, sparseSuper) ? 1 : 0);
                }

                buf = ReadBlock(block);
                loaded = n;
            }

            int off = (int)(g % perBlock) * descSize;
            long table = U32(buf!, off + 0x08);
            long groupFree = U16(buf!, off + 0x0C);
            if (is64 && descSize >= 64)
            {
                table |= (long)U32(buf!, off + 0x28) << 32;
                groupFree |= (long)U16(buf!, off + 0x2C) << 16;
            }

            tables[g] = table;
            free += groupFree;
        }

        _inodeTables = tables;
        _freeBlocks = Math.Min(free, _blocksCount);
        _journalInode = (U32(sb, 0x5C) & CompatHasJournal) != 0 ? U32(sb, 0xE0) : 0;
        Kind = parsed.Kind;
        Label = parsed.VolumeName;
    }

    private static bool GroupHasSuper(long group, bool sparseSuper)
    {
        if (!sparseSuper || group <= 1)
        {
            return true;
        }

        return IsPower(group, 3) || IsPower(group, 5) || IsPower(group, 7);
    }

    private static bool IsPower(long n, int b)
    {
        while (n % b == 0)
        {
            n /= b;
        }

        return n == 1;
    }

    // ------------------------------------------------------------------ journal

    private const string LostChanges = " Changes recorded only in the journal are not shown.";

    /// <summary>
    /// Replays the journal in memory: from here on reads of recovered blocks come from their journal copies, and
    /// the superblock and group descriptors are read again from that view. The device is not changed.
    /// </summary>
    private void ReplayJournal(byte[] rawSuperblock)
    {
        if (_journalInode == 0)
        {
            JournalPending = true;
            _warnings.Add("The file system was not unmounted cleanly and its journal is on a separate device, so it was not replayed." + LostChanges);
            return;
        }

        ExtJournal.Result result;
        try
        {
            var journal = ReadInode(_journalInode);
            var runs = MapBlocks(journal);
            long journalBlocks = journal.Size / _blockSize;

            long Physical(long logical)
            {
                int i = FindRun(runs, logical);
                return i >= 0
                    ? runs[i].Phys + (logical - runs[i].Logical)
                    : throw new FsException($"Block {logical} of the journal is not allocated.");
            }

            result = ExtJournal.Replay(
                (logical, buf) => _device.Read(CheckedBlock(Physical(logical)) * _blockSize, buf.AsSpan(0, _blockSize)),
                journalBlocks,
                _blockSize,
                _blocksCount);

            var blocks = result.Blocks.Keys.Order().ToArray();
            var offsets = new long[blocks.Length];
            var escaped = new bool[blocks.Length];
            for (int i = 0; i < blocks.Length; i++)
            {
                var replayed = result.Blocks[blocks[i]];
                offsets[i] = Physical(replayed.JournalBlock) * _blockSize;
                escaped[i] = replayed.Escaped;
            }

            _replayBlocks = blocks;
            _replayOffsets = offsets;
            _replayEscaped = escaped;
            _blockCache.Clear();
            _dirCache.Clear();

            // The file system as it is after recovery.
            var recovered = new byte[1024];
            ReadAt(SuperblockOffset, recovered);
            ReadGeometry(recovered);
        }
        catch (FsException ex)
        {
            // The journal or the metadata it gives is unusable: show the device as it is outside the journal.
            _replayBlocks = [];
            _replayOffsets = [];
            _replayEscaped = [];
            _blockCache.Clear();
            _dirCache.Clear();
            ReadGeometry(rawSuperblock);
            JournalPending = true;
            _warnings.Add("The file system was not unmounted cleanly and its journal could not be replayed: " + ex.Message + LostChanges);
            return;
        }

        ReplayedTransactions = result.Transactions;
        JournalReplayed = result.Transactions > 0;
        _warnings.AddRange(result.Warnings);
        if (result.FastCommit && result.Transactions > 0)
        {
            _warnings.Add("The journal uses fast commits, which are not replayed: the very last changes may be missing.");
        }
    }

    // ------------------------------------------------------------------ blocks

    /// <summary>Reads the device with the replayed journal applied.</summary>
    private void ReadAt(long offset, Span<byte> buffer)
    {
        while (!buffer.IsEmpty)
        {
            long block = offset / _blockSize;
            int inBlock = (int)(offset % _blockSize);
            int i = _replayBlocks.Length == 0 ? -1 : Array.BinarySearch(_replayBlocks, block);
            int n;
            if (i >= 0)
            {
                n = Math.Min(buffer.Length, _blockSize - inBlock);
                _device.Read(_replayOffsets[i] + inBlock, buffer[..n]);
                if (_replayEscaped[i] && inBlock < 4)
                {
                    // The journal stores such a block with its first four bytes zeroed.
                    int m = Math.Min(4 - inBlock, n);
                    JournalMagicBytes.AsSpan(inBlock, m).CopyTo(buffer);
                }
            }
            else
            {
                // The device itself, up to the next replayed block.
                n = buffer.Length;
                int next = ~i;
                if (_replayBlocks.Length > 0 && next < _replayBlocks.Length)
                {
                    n = (int)Math.Min(n, (_replayBlocks[next] * _blockSize) - offset);
                }

                _device.Read(offset, buffer[..n]);
            }

            offset += n;
            buffer = buffer[n..];
        }
    }

    private long CheckedBlock(long block) => block > 0 && block < _blocksCount
        ? block
        : throw new FsException($"Corrupt ext file system: block {block} is out of range.");

    /// <summary>A metadata block (cached; the array must not be changed).</summary>
    private byte[] ReadBlock(long block)
    {
        CheckedBlock(block);
        if (_blockCache.TryGetValue(block, out var cached))
        {
            return cached;
        }

        var data = new byte[_blockSize];
        ReadAt(block * _blockSize, data);
        if (_blockCache.Count >= MaxCachedBlocks)
        {
            _blockCache.Clear();
        }

        _blockCache[block] = data;
        return data;
    }

    // ------------------------------------------------------------------ inodes

    private sealed class Inode
    {
        public uint Number;
        public uint Mode;
        public uint Uid;
        public uint Gid;
        public uint Flags;
        public uint Links;
        public long Size;
        public long ATime;
        public long MTime;
        public long CTime;
        public long BlocksLo;
        public long FileAcl;
        public byte[] Block = [];
        public byte[] Raw = [];

        public FsEntryType Type => FsMode.TypeOf(Mode);
    }

    private Inode ReadInode(uint number)
    {
        if (number == 0 || number > _inodesCount)
        {
            throw new FsException($"Corrupt ext file system: inode {number} is out of range.");
        }

        long group = (number - 1) / _inodesPerGroup;
        long index = (number - 1) % _inodesPerGroup;
        long pos = (_inodeTables[group] * _blockSize) + (index * _inodeSize);
        var block = ReadBlock(pos / _blockSize);
        var raw = block.AsSpan((int)(pos % _blockSize), _inodeSize).ToArray();

        var ino = new Inode
        {
            Number = number,
            Raw = raw,
            Mode = U16(raw, 0x00),
            Uid = U16(raw, 0x02) | ((uint)U16(raw, 0x78) << 16),
            Gid = U16(raw, 0x18) | ((uint)U16(raw, 0x7A) << 16),
            Links = U16(raw, 0x1A),
            BlocksLo = U32(raw, 0x1C),
            Flags = U32(raw, 0x20),
            Block = raw.AsSpan(0x28, 60).ToArray(),
            FileAcl = U32(raw, 0x68) | ((long)U16(raw, 0x76) << 32),
        };

        long size = U32(raw, 0x04);
        if (ino.Type is FsEntryType.File or FsEntryType.Directory)
        {
            size |= (long)U32(raw, 0x6C) << 32;
        }

        ino.Size = size;
        int extra = _inodeSize > 128 ? U16(raw, 0x80) : 0;
        ino.CTime = Time(raw, 0x0C, 0x84, extra);
        ino.MTime = Time(raw, 0x10, 0x88, extra);
        ino.ATime = Time(raw, 0x08, 0x8C, extra);
        return ino;
    }

    /// <summary>Seconds of a timestamp: the signed 32-bit field plus the epoch bits of its extra field.</summary>
    private long Time(byte[] raw, int at, int extraAt, int extraIsize)
    {
        long seconds = (int)U32(raw, at);
        if (extraIsize > 0 && extraAt + 4 <= 128 + extraIsize && extraAt + 4 <= _inodeSize)
        {
            seconds += (long)(U32(raw, extraAt) & 3) << 32;
        }

        return seconds;
    }

    /// <summary>The value of the in-inode extended attribute "system.data" (the rest of inline data).</summary>
    private byte[]? InlineDataXattr(Inode ino)
    {
        if (_inodeSize <= 128)
        {
            return null;
        }

        var raw = ino.Raw;
        int extra = U16(raw, 0x80);
        int start = 128 + extra;
        if (extra < 4 || start + 8 > _inodeSize || U32(raw, start) != XattrMagic)
        {
            return null;
        }

        int valueBase = start + 4;
        int pos = valueBase;
        int end = _inodeSize;
        while (pos + 16 <= end && U32(raw, pos) != 0)
        {
            int nameLen = raw[pos];
            int nameIndex = raw[pos + 1];
            int valueOffs = U16(raw, pos + 2);
            uint valueInum = U32(raw, pos + 4);
            long valueSize = U32(raw, pos + 8);
            if (pos + 16 + nameLen > end)
            {
                break;
            }

            bool data = nameIndex == 7 && raw.AsSpan(pos + 16, nameLen).SequenceEqual("data"u8);
            pos += (16 + nameLen + 3) & ~3;
            if (data && valueInum == 0 && valueBase + valueOffs + valueSize <= end)
            {
                return raw.AsSpan(valueBase + valueOffs, (int)valueSize).ToArray();
            }
        }

        return null;
    }

    private byte[] InlineBytes(Inode ino)
    {
        if (ino.Size > 60 + _inodeSize)
        {
            throw new FsException($"Corrupt ext file system: inline inode {ino.Number} is too large.");
        }

        var data = new byte[ino.Size];
        int first = (int)Math.Min(60, ino.Size);
        ino.Block.AsSpan(0, first).CopyTo(data);
        if (ino.Size > 60 && InlineDataXattr(ino) is { } extra)
        {
            extra.AsSpan(0, (int)Math.Min(extra.Length, ino.Size - 60)).CopyTo(data.AsSpan(60));
        }

        return data;
    }

    // ------------------------------------------------------------------ block mapping

    /// <summary>Contiguous run of file blocks; blocks outside every run are holes (or unwritten extents).</summary>
    private readonly record struct Run(long Logical, long Phys, long Count);

    private List<Run> MapBlocks(Inode ino)
    {
        var runs = new List<Run>();
        long fileBlocks = (ino.Size + _blockSize - 1) / _blockSize;
        if ((ino.Flags & FlagExtents) != 0)
        {
            WalkExtents(ino.Block, runs, 0, ino.Number);
            runs.Sort(static (a, b) => a.Logical.CompareTo(b.Logical));
        }
        else
        {
            long logical = 0;
            for (int i = 0; i < 12 && logical < fileBlocks; i++, logical++)
            {
                AddBlock(runs, logical, U32(ino.Block, i * 4), ino.Number);
            }

            for (int level = 1; level <= 3 && logical < fileBlocks; level++)
            {
                logical = WalkIndirect(U32(ino.Block, (11 + level) * 4), level, logical, fileBlocks, runs, ino.Number);
            }
        }

        return runs;
    }

    private void AddBlock(List<Run> runs, long logical, long phys, uint inode)
    {
        if (phys == 0)
        {
            return;
        }

        if (phys >= _blocksCount)
        {
            throw new FsException($"Corrupt ext file system: a block of inode {inode} is out of range.");
        }

        if (runs.Count > 0)
        {
            var last = runs[^1];
            if (last.Logical + last.Count == logical && last.Phys + last.Count == phys)
            {
                runs[^1] = last with { Count = last.Count + 1 };
                return;
            }
        }

        runs.Add(new Run(logical, phys, 1));
    }

    private long WalkIndirect(long block, int level, long logical, long fileBlocks, List<Run> runs, uint inode)
    {
        int perBlock = _blockSize / 4;
        long span = 1;
        for (int i = 1; i < level; i++)
        {
            span *= perBlock;
        }

        if (block == 0)
        {
            return logical + (span * perBlock); // hole covering the whole subtree
        }

        var buf = ReadBlock(block);
        for (int i = 0; i < perBlock && logical < fileBlocks; i++)
        {
            uint entry = U32(buf, i * 4);
            if (level == 1)
            {
                AddBlock(runs, logical, entry, inode);
                logical++;
            }
            else
            {
                logical = WalkIndirect(entry, level - 1, logical, fileBlocks, runs, inode);
            }
        }

        return logical;
    }

    private void WalkExtents(ReadOnlySpan<byte> node, List<Run> runs, int level, uint inode)
    {
        if (U16(node, 0) != ExtentMagic)
        {
            throw new FsException($"Corrupt ext file system: bad extent header in inode {inode}.");
        }

        int entries = U16(node, 2);
        int depth = U16(node, 6);
        if (level > 6 || 12 + (entries * 12) > node.Length)
        {
            throw new FsException($"Corrupt ext file system: bad extent tree in inode {inode}.");
        }

        for (int i = 0; i < entries; i++)
        {
            int o = 12 + (i * 12);
            if (depth == 0)
            {
                long logical = U32(node, o);
                int len = U16(node, o + 4);
                long phys = ((long)U16(node, o + 6) << 32) | U32(node, o + 8);
                if (len == 0 || len > 32768)
                {
                    continue; // unwritten extent: reads as zeros
                }

                if (phys <= 0 || phys + len > _blocksCount)
                {
                    throw new FsException($"Corrupt ext file system: an extent of inode {inode} is out of range.");
                }

                runs.Add(new Run(logical, phys, len));
            }
            else
            {
                long child = U32(node, o + 4) | ((long)U16(node, o + 8) << 32);
                WalkExtents(ReadBlock(child), runs, level + 1, inode);
            }
        }
    }

    /// <summary>Index of the run holding <paramref name="logical"/>, or the complement of the next run's index.</summary>
    private static int FindRun(List<Run> runs, long logical)
    {
        int lo = 0;
        int hi = runs.Count - 1;
        while (lo <= hi)
        {
            int mid = (lo + hi) >> 1;
            var r = runs[mid];
            if (logical < r.Logical)
            {
                hi = mid - 1;
            }
            else if (logical >= r.Logical + r.Count)
            {
                lo = mid + 1;
            }
            else
            {
                return mid;
            }
        }

        return ~lo;
    }

    /// <summary>Reads file data at <paramref name="offset"/>; holes read as zeros. The range must be inside the file.</summary>
    private void ReadRuns(List<Run> runs, long offset, Span<byte> buffer)
    {
        while (!buffer.IsEmpty)
        {
            long block = offset / _blockSize;
            int inBlock = (int)(offset % _blockSize);
            int i = FindRun(runs, block);
            int n;
            if (i >= 0)
            {
                var run = runs[i];
                long left = ((run.Logical + run.Count - block) * _blockSize) - inBlock;
                n = (int)Math.Min(buffer.Length, left);
                ReadAt(((run.Phys + (block - run.Logical)) * _blockSize) + inBlock, buffer[..n]);
            }
            else
            {
                int next = ~i;
                long holeEnd = next < runs.Count ? runs[next].Logical * _blockSize : long.MaxValue;
                n = (int)Math.Min(buffer.Length, holeEnd - offset);
                buffer[..n].Clear();
            }

            offset += n;
            buffer = buffer[n..];
        }
    }

    private byte[] ReadAll(Inode ino, long limit)
    {
        if (ino.Size > limit)
        {
            throw new FsException($"Corrupt ext file system: inode {ino.Number} is unexpectedly large.");
        }

        var data = new byte[ino.Size];
        ReadRuns(MapBlocks(ino), 0, data);
        return data;
    }

    // ------------------------------------------------------------------ directories

    private readonly record struct DirEntry(uint Inode, string Name, byte FileType);

    private sealed class DirectoryContent(List<DirEntry> entries, bool casefold)
    {
        private readonly Dictionary<string, uint> _byName = BuildIndex(entries);

        public List<DirEntry> Entries { get; } = entries;

        public uint? Find(string name)
        {
            if (_byName.TryGetValue(name, out uint inode))
            {
                return inode;
            }

            if (casefold)
            {
                foreach (var e in Entries)
                {
                    if (string.Equals(e.Name, name, StringComparison.OrdinalIgnoreCase))
                    {
                        return e.Inode;
                    }
                }
            }

            return null;
        }

        private static Dictionary<string, uint> BuildIndex(List<DirEntry> entries)
        {
            var index = new Dictionary<string, uint>(entries.Count, StringComparer.Ordinal);
            foreach (var e in entries)
            {
                index.TryAdd(e.Name, e.Inode);
            }

            return index;
        }
    }

    private static void ParseDirBlock(ReadOnlySpan<byte> block, List<DirEntry> entries)
    {
        int pos = 0;
        while (pos + 8 <= block.Length)
        {
            uint inode = U32(block, pos);
            int recLen = U16(block, pos + 4);
            int nameLen = block[pos + 6];
            if (recLen == 0 && block.Length == 65536)
            {
                recLen = 65536;
            }

            if (recLen < 8 || pos + recLen > block.Length)
            {
                break;
            }

            // Entries with inode 0 are unused space, htree index nodes and checksum tails.
            if (inode != 0 && nameLen > 0 && 8 + nameLen <= recLen)
            {
                var name = block.Slice(pos + 8, nameLen);
                bool dot = name.SequenceEqual("."u8) || name.SequenceEqual(".."u8);
                if (!dot)
                {
                    entries.Add(new DirEntry(inode, Encoding.UTF8.GetString(name), block[pos + 7]));
                }
            }

            pos += recLen;
        }
    }

    private DirectoryContent ReadDirectory(Inode ino)
    {
        if (_dirCache.TryGetValue(ino.Number, out var cached))
        {
            return cached;
        }

        var entries = new List<DirEntry>();
        if ((ino.Flags & FlagInlineData) != 0)
        {
            // i_block: the parent inode (4 bytes), then entries; the rest lives in "system.data".
            int first = (int)Math.Min(60, ino.Size);
            if (first > 4)
            {
                ParseDirBlock(ino.Block.AsSpan(4, first - 4), entries);
            }

            if (InlineDataXattr(ino) is { Length: > 0 } extra)
            {
                ParseDirBlock(extra, entries);
            }
        }
        else
        {
            if (ino.Size > 1L << 32)
            {
                throw new FsException($"Corrupt ext file system: directory inode {ino.Number} is too large.");
            }

            long blocks = ino.Size / _blockSize;
            foreach (var run in MapBlocks(ino))
            {
                for (long i = 0; i < run.Count && run.Logical + i < blocks; i++)
                {
                    ParseDirBlock(ReadBlock(run.Phys + i), entries);
                }
            }
        }

        var content = new DirectoryContent(entries, (ino.Flags & FlagCasefold) != 0);
        if (_dirCache.Count >= MaxCachedDirectories)
        {
            _dirCache.Clear();
        }

        _dirCache[ino.Number] = content;
        return content;
    }

    /// <summary>The inode of a normalized path, or null if it does not exist. Symbolic links are not followed.</summary>
    private Inode? Resolve(string path)
    {
        var inode = ReadInode(RootInode);
        foreach (var part in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (inode.Type != FsEntryType.Directory)
            {
                return null;
            }

            if (ReadDirectory(inode).Find(part) is not { } child)
            {
                return null;
            }

            inode = ReadInode(child);
        }

        return inode;
    }

    private string LinkTarget(Inode ino)
    {
        if (ino.Size > 65536)
        {
            throw new FsException($"Corrupt ext file system: symbolic link inode {ino.Number} is too long.");
        }

        byte[] target;
        if ((ino.Flags & FlagInlineData) != 0)
        {
            target = InlineBytes(ino);
        }
        else
        {
            long eaBlocks = ino.FileAcl != 0 ? _blockSize / 512 : 0;
            bool fast = ino.Size < 60 && (ino.BlocksLo - eaBlocks == 0
                || ((ino.Flags & FlagExtents) != 0 && U16(ino.Block, 0) != ExtentMagic));
            target = fast ? ino.Block.AsSpan(0, (int)ino.Size).ToArray() : ReadAll(ino, 65536);
        }

        int nul = Array.IndexOf(target, (byte)0);
        return Encoding.UTF8.GetString(nul >= 0 ? target.AsSpan(0, nul) : target);
    }

    private static DateTime FromUnix(long seconds) => seconds <= 0 ? DateTime.UnixEpoch : DateTime.UnixEpoch.AddSeconds(seconds);

    private static FsEntry ToEntry(string path, Inode ino)
    {
        var type = ino.Type;
        uint device = 0;
        if (type is FsEntryType.CharDevice or FsEntryType.BlockDevice)
        {
            uint old = U32(ino.Block, 0);
            device = old != 0 ? old : U32(ino.Block, 4);
        }

        return new FsEntry
        {
            Name = path == FsPath.Root ? string.Empty : FsPath.GetName(path),
            Path = path,
            Type = type,
            Size = ino.Size,
            Mode = ino.Mode & 0xFFF,
            Uid = ino.Uid,
            Gid = ino.Gid,
            ModifiedUtc = FromUnix(ino.MTime),
            AccessedUtc = FromUnix(ino.ATime),
            ChangedUtc = FromUnix(ino.CTime),
            Inode = ino.Number,
            Links = ino.Links,
            Device = device,
        };
    }

    private static FsEntryType DirentType(byte type) => type switch
    {
        1 => FsEntryType.File,
        2 => FsEntryType.Directory,
        3 => FsEntryType.CharDevice,
        4 => FsEntryType.BlockDevice,
        5 => FsEntryType.Fifo,
        6 => FsEntryType.Socket,
        7 => FsEntryType.Symlink,
        _ => FsEntryType.Unknown,
    };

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
                throw new FsException(FsError.Corrupt, "Corrupt ext file system: " + ex.Message, ex);
            }
        }
    }

    // ------------------------------------------------------------------ IFileSystem

    public FsEntry Stat(string path) => TryStat(path) ?? throw new FsException(FsError.NotFound, $"{path}: not found");

    public FsEntry? TryStat(string path)
    {
        path = FsPath.Normalize(path);
        return Guard(() => Resolve(path) is { } inode ? ToEntry(path, inode) : null);
    }

    public IReadOnlyList<FsEntry> List(string path)
    {
        path = FsPath.Normalize(path);
        return Guard<IReadOnlyList<FsEntry>>(() =>
        {
            var dir = Resolve(path) ?? throw new FsException(FsError.NotFound, $"{path}: not found");
            if (dir.Type != FsEntryType.Directory)
            {
                throw new FsException(FsError.NotDirectory, $"{path}: not a directory");
            }

            var content = ReadDirectory(dir);
            var result = new List<FsEntry>(content.Entries.Count);
            foreach (var e in content.Entries)
            {
                string child = FsPath.Combine(path, e.Name);
                try
                {
                    result.Add(ToEntry(child, ReadInode(e.Inode)));
                }
                catch (FsException)
                {
                    result.Add(new FsEntry { Name = e.Name, Path = child, Type = DirentType(e.FileType), Inode = e.Inode });
                }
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
            var inode = Resolve(path) ?? throw new FsException(FsError.NotFound, $"{path}: not found");
            switch (inode.Type)
            {
                case FsEntryType.File:
                    return (inode.Flags & FlagInlineData) != 0
                        ? new FileHandle(this, path, inode.Size, null, InlineBytes(inode))
                        : new FileHandle(this, path, inode.Size, MapBlocks(inode), null);
                case FsEntryType.Directory:
                    throw new FsException(FsError.IsDirectory, $"{path}: is a directory");
                default:
                    throw new FsException(FsError.NotSupported, $"{path}: not a regular file");
            }
        });
    }

    public string ReadLink(string path)
    {
        path = FsPath.Normalize(path);
        return Guard(() =>
        {
            var inode = Resolve(path) ?? throw new FsException(FsError.NotFound, $"{path}: not found");
            return inode.Type == FsEntryType.Symlink
                ? LinkTarget(inode)
                : throw new FsException(FsError.InvalidName, $"{path}: not a symbolic link");
        });
    }

    private FsException ReadOnlyError() => new(FsError.ReadOnly,
        "This file system can only be read: it uses " + string.Join(", ", Superblock.ManagedReadFeatures) + ".");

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
            _blockCache.Clear();
            _dirCache.Clear();
        }

        if (_ownsDevice)
        {
            _device.Dispose();
        }
    }

    private static uint U32(ReadOnlySpan<byte> b, int o) => BinaryPrimitives.ReadUInt32LittleEndian(b[o..]);

    private static ushort U16(ReadOnlySpan<byte> b, int o) => BinaryPrimitives.ReadUInt16LittleEndian(b[o..]);

    /// <summary>Open regular file: block runs on the device, or the bytes of an inline file.</summary>
    private sealed class FileHandle(ExtReader fs, string path, long length, List<Run>? runs, byte[]? inline) : IFileHandle
    {
        public string Path { get; } = path;

        public long Length { get; } = length;

        public bool CanWrite => false;

        public int Read(long offset, Span<byte> buffer)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(offset);
            if (offset >= Length || buffer.IsEmpty)
            {
                return 0;
            }

            int n = (int)Math.Min(buffer.Length, Length - offset);
            if (inline is not null)
            {
                inline.AsSpan((int)offset, n).CopyTo(buffer);
                return n;
            }

            var target = buffer[..n];
            lock (fs._gate)
            {
                ObjectDisposedException.ThrowIf(fs._disposed, fs);
                fs.ReadRuns(runs!, offset, target);
            }

            return n;
        }

        public void Write(long offset, ReadOnlySpan<byte> data) => throw fs.ReadOnlyError();

        public void SetLength(long length) => throw fs.ReadOnlyError();

        public void Dispose()
        {
        }
    }
}
