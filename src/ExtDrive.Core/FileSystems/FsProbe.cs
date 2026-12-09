using System.Buffers.Binary;
using System.Text;
using ExtDrive.Core.IO;

namespace ExtDrive.Core.FileSystems;

/// <summary>What was found at the start of a partition.</summary>
public sealed record FsProbeResult
{
    public FsKind Kind { get; init; }

    public string Label { get; init; } = string.Empty;

    public string Uuid { get; init; } = string.Empty;

    /// <summary>File system size from its superblock (0 if unknown).</summary>
    public long Size { get; init; }

    public ExtSuperblock? Ext { get; init; }

    public SquashFsSuperblockInfo? Squash { get; init; }

    /// <summary>ExtDrive can open it (ext2/3/4, SquashFS).</summary>
    public bool IsSupported => Kind is FsKind.Ext2 or FsKind.Ext3 or FsKind.Ext4 or FsKind.SquashFs;

    public bool IsExt => Kind is FsKind.Ext2 or FsKind.Ext3 or FsKind.Ext4;

    public string KindName => Kind switch
    {
        FsKind.Ext2 => "ext2",
        FsKind.Ext3 => "ext3",
        FsKind.Ext4 => "ext4",
        FsKind.SquashFs => "SquashFS",
        FsKind.Fat => "FAT",
        FsKind.ExFat => "exFAT",
        FsKind.Ntfs => "NTFS",
        FsKind.Swap => "swap",
        FsKind.F2fs => "F2FS",
        FsKind.Btrfs => "Btrfs",
        FsKind.Xfs => "XFS",
        _ => string.Empty,
    };
}

/// <summary>SquashFS superblock summary.</summary>
public sealed record SquashFsSuperblockInfo(string Compression, int BlockSize, long BytesUsed, uint Inodes, DateTime Created);

/// <summary>Detects the file system of a partition by its signatures.</summary>
public static class FsProbe
{
    public static FsProbeResult Probe(IBlockDevice device)
    {
        if (device.Length < 4096)
        {
            return new FsProbeResult();
        }

        byte[] head = device.ReadBytesClamped(0, 69 * 1024);

        if (BinaryPrimitives.ReadUInt16LittleEndian(head.AsSpan(1024 + 56)) == ExtSuperblock.Magic)
        {
            var sb = ExtSuperblock.Parse(head.AsSpan(1024, 1024));
            if (sb is not null)
            {
                return new FsProbeResult
                {
                    Kind = sb.Kind,
                    Label = sb.VolumeName,
                    Uuid = sb.Uuid.ToString(),
                    Size = sb.BlocksCount * sb.BlockSize,
                    Ext = sb,
                };
            }
        }

        if (head[0] == (byte)'h' && head[1] == (byte)'s' && head[2] == (byte)'q' && head[3] == (byte)'s')
        {
            int major = BinaryPrimitives.ReadUInt16LittleEndian(head.AsSpan(28));
            long used = (long)BinaryPrimitives.ReadUInt64LittleEndian(head.AsSpan(40));
            int compression = BinaryPrimitives.ReadUInt16LittleEndian(head.AsSpan(20));
            uint inodes = BinaryPrimitives.ReadUInt32LittleEndian(head.AsSpan(4));
            uint time = BinaryPrimitives.ReadUInt32LittleEndian(head.AsSpan(8));
            int blockSize = (int)BinaryPrimitives.ReadUInt32LittleEndian(head.AsSpan(12));
            if (major == 4)
            {
                return new FsProbeResult
                {
                    Kind = FsKind.SquashFs,
                    Size = used,
                    Squash = new SquashFsSuperblockInfo(SquashCompressionName(compression), blockSize, used, inodes,
                        DateTime.UnixEpoch.AddSeconds(time)),
                };
            }
        }

        string oem = Encoding.ASCII.GetString(head, 3, 8);
        if (oem == "NTFS    ")
        {
            return new FsProbeResult { Kind = FsKind.Ntfs };
        }

        if (oem == "EXFAT   ")
        {
            return new FsProbeResult { Kind = FsKind.ExFat };
        }

        if (head[510] == 0x55 && head[511] == 0xAA)
        {
            if (Encoding.ASCII.GetString(head, 82, 5) == "FAT32")
            {
                return new FsProbeResult { Kind = FsKind.Fat, Label = Encoding.ASCII.GetString(head, 71, 11).Trim() };
            }

            if (Encoding.ASCII.GetString(head, 54, 4) == "FAT1")
            {
                return new FsProbeResult { Kind = FsKind.Fat, Label = Encoding.ASCII.GetString(head, 43, 11).Trim() };
            }
        }

        if (Encoding.ASCII.GetString(head, 4096 - 10, 10) is "SWAPSPACE2" or "SWAP-SPACE")
        {
            return new FsProbeResult { Kind = FsKind.Swap };
        }

        if (BinaryPrimitives.ReadUInt32LittleEndian(head.AsSpan(1024)) == 0xF2F52010)
        {
            return new FsProbeResult { Kind = FsKind.F2fs };
        }

        if (Encoding.ASCII.GetString(head, 0, 4) == "XFSB")
        {
            return new FsProbeResult { Kind = FsKind.Xfs };
        }

        if (head.Length >= 0x10040 + 8 && Encoding.ASCII.GetString(head, 0x10040, 8) == "_BHRfS_M")
        {
            return new FsProbeResult { Kind = FsKind.Btrfs };
        }

        return new FsProbeResult();
    }

    public static string SquashCompressionName(int id) => id switch
    {
        1 => "gzip",
        2 => "lzma",
        3 => "lzo",
        4 => "xz",
        5 => "lz4",
        6 => "zstd",
        _ => $"#{id}",
    };
}

/// <summary>The ext2/3/4 superblock (the fields ExtDrive shows or checks).</summary>
public sealed record ExtSuperblock
{
    public const ushort Magic = 0xEF53;

    // Feature bits (see linux/fs/ext4/ext4.h).
    public const uint CompatHasJournal = 0x4;
    public const uint IncompatRecover = 0x4;
    public const uint IncompatJournalDev = 0x8;

    /// <summary>Incompatible features lwext4 understands: such file systems are opened for writing.</summary>
    public const uint SupportedIncompat = 0x2 | 0x4 | 0x10 | 0x40 | 0x80 | 0x100 | 0x200 | 0x2000;

    /// <summary>
    /// Incompatible features lwext4 does not understand but ExtDrive's own reader (<c>ExtReader</c>) does:
    /// ea_inode, large_dir, inline_data, casefold. Such file systems are opened read-only.
    /// </summary>
    public const uint ManagedReadIncompat = 0x400 | 0x4000 | 0x8000 | 0x20000;

    /// <summary>Read-only compatible features lwext4 can write.</summary>
    public const uint WritableRoCompat = 0x1 | 0x2 | 0x8 | 0x10 | 0x20 | 0x40 | 0x400;

    private static readonly (uint Bit, string Name)[] CompatNames =
    [
        (0x1, "dir_prealloc"), (0x2, "imagic_inodes"), (0x4, "has_journal"), (0x8, "ext_attr"), (0x10, "resize_inode"),
        (0x20, "dir_index"), (0x40, "lazy_bg"), (0x200, "sparse_super2"), (0x400, "fast_commit"), (0x800, "stable_inodes"),
        (0x1000, "orphan_file"),
    ];

    private static readonly (uint Bit, string Name)[] IncompatNames =
    [
        (0x1, "compression"), (0x2, "filetype"), (0x4, "needs_recovery"), (0x8, "journal_dev"), (0x10, "meta_bg"),
        (0x40, "extent"), (0x80, "64bit"), (0x100, "mmp"), (0x200, "flex_bg"), (0x400, "ea_inode"), (0x1000, "dirdata"),
        (0x2000, "metadata_csum_seed"), (0x4000, "large_dir"), (0x8000, "inline_data"), (0x10000, "encrypt"),
        (0x20000, "casefold"),
    ];

    private static readonly (uint Bit, string Name)[] RoCompatNames =
    [
        (0x1, "sparse_super"), (0x2, "large_file"), (0x4, "btree_dir"), (0x8, "huge_file"), (0x10, "uninit_bg"),
        (0x20, "dir_nlink"), (0x40, "extra_isize"), (0x80, "snapshot"), (0x100, "quota"), (0x200, "bigalloc"),
        (0x400, "metadata_csum"), (0x800, "replica"), (0x1000, "read-only"), (0x2000, "project"), (0x4000, "shared_blocks"),
        (0x8000, "verity"), (0x10000, "orphan_present"),
    ];

    public long InodesCount { get; init; }

    public long BlocksCount { get; init; }

    public long FreeBlocks { get; init; }

    public long FreeInodes { get; init; }

    public int BlockSize { get; init; }

    /// <summary>1 = cleanly unmounted, 2 = errors detected; 0 = mounted or not cleanly unmounted.</summary>
    public ushort State { get; init; }

    public DateTime LastMounted { get; init; }

    public DateTime LastWritten { get; init; }

    public DateTime LastChecked { get; init; }

    public int MountCount { get; init; }

    public int MaxMountCount { get; init; }

    public uint FeatureCompat { get; init; }

    public uint FeatureIncompat { get; init; }

    public uint FeatureRoCompat { get; init; }

    public Guid Uuid { get; init; }

    public string VolumeName { get; init; } = string.Empty;

    public string LastMountedOn { get; init; } = string.Empty;

    public uint JournalInode { get; init; }

    public uint ErrorCount { get; init; }

    public bool HasJournal => (FeatureCompat & CompatHasJournal) != 0;

    /// <summary>The journal holds transactions that were not written to their place (unsafe removal).</summary>
    public bool NeedsRecovery => (FeatureIncompat & IncompatRecover) != 0;

    public bool IsClean => (State & 1) != 0 && (State & 2) == 0;

    public bool HasErrors => (State & 2) != 0 || ErrorCount > 0;

    public FsKind Kind
    {
        get
        {
            const uint ext4Incompat = 0x40 | 0x80 | 0x200 | 0x400 | 0x2000 | 0x4000 | 0x8000 | 0x10000 | 0x20000;
            const uint ext4RoCompat = 0x8 | 0x20 | 0x40 | 0x200 | 0x400 | 0x10;
            if ((FeatureIncompat & ext4Incompat) != 0 || (FeatureRoCompat & ext4RoCompat) != 0)
            {
                return FsKind.Ext4;
            }

            return HasJournal ? FsKind.Ext3 : FsKind.Ext2;
        }
    }

    /// <summary>Incompatible features that prevent opening the file system at all.</summary>
    public IReadOnlyList<string> UnsupportedFeatures =>
        Names(IncompatNames, FeatureIncompat & ~(SupportedIncompat | ManagedReadIncompat));

    /// <summary>Incompatible features lwext4 does not open: they are read by ExtDrive's own reader.</summary>
    public IReadOnlyList<string> ManagedReadFeatures => Names(IncompatNames, FeatureIncompat & ManagedReadIncompat);

    /// <summary>Features that allow only read-only access.</summary>
    public IReadOnlyList<string> ReadOnlyFeatures =>
        [.. ManagedReadFeatures, .. Names(RoCompatNames, FeatureRoCompat & ~WritableRoCompat)];

    /// <summary>The file system can be opened (by lwext4 or, read-only, by ExtDrive's own reader).</summary>
    public bool CanOpen => (FeatureIncompat & ~(SupportedIncompat | ManagedReadIncompat)) == 0;

    /// <summary>lwext4 can open the file system.</summary>
    public bool NativeCanOpen => (FeatureIncompat & ~SupportedIncompat) == 0;

    /// <summary>Only ExtDrive's own read-only reader can open the file system (lwext4 cannot).</summary>
    public bool NeedsManagedReader => CanOpen && !NativeCanOpen;

    public bool CanWrite => NativeCanOpen && (FeatureRoCompat & ~WritableRoCompat) == 0;

    public IReadOnlyList<string> FeatureNames =>
        [.. Names(CompatNames, FeatureCompat), .. Names(IncompatNames, FeatureIncompat), .. Names(RoCompatNames, FeatureRoCompat)];

    private static List<string> Names((uint Bit, string Name)[] table, uint bits)
    {
        var names = new List<string>();
        foreach (var (bit, name) in table)
        {
            if ((bits & bit) != 0)
            {
                names.Add(name);
                bits &= ~bit;
            }
        }

        for (int i = 0; i < 32; i++)
        {
            if ((bits & (1u << i)) != 0)
            {
                names.Add($"0x{1u << i:X}");
            }
        }

        return names;
    }

    /// <summary>Parses the 1024-byte superblock; null if it is not a sane ext superblock.</summary>
    public static ExtSuperblock? Parse(ReadOnlySpan<byte> s)
    {
        if (s.Length < 1024 || BinaryPrimitives.ReadUInt16LittleEndian(s[56..]) != Magic)
        {
            return null;
        }

        uint logBlock = BinaryPrimitives.ReadUInt32LittleEndian(s[24..]);
        if (logBlock > 6)
        {
            return null;
        }

        uint incompat = BinaryPrimitives.ReadUInt32LittleEndian(s[96..]);
        bool is64 = (incompat & 0x80) != 0;
        ushort descSize = BinaryPrimitives.ReadUInt16LittleEndian(s[254..]);
        long blocks = BinaryPrimitives.ReadUInt32LittleEndian(s[4..]);
        long free = BinaryPrimitives.ReadUInt32LittleEndian(s[12..]);
        if (is64 && descSize >= 64)
        {
            blocks |= (long)BinaryPrimitives.ReadUInt32LittleEndian(s[336..]) << 32;
            free |= (long)BinaryPrimitives.ReadUInt32LittleEndian(s[344..]) << 32;
        }

        return new ExtSuperblock
        {
            InodesCount = BinaryPrimitives.ReadUInt32LittleEndian(s),
            BlocksCount = blocks,
            FreeBlocks = free,
            FreeInodes = BinaryPrimitives.ReadUInt32LittleEndian(s[16..]),
            BlockSize = 1024 << (int)logBlock,
            LastMounted = Time(s, 44, 0x274 + 1),
            LastWritten = Time(s, 48, 0x274),
            MountCount = BinaryPrimitives.ReadUInt16LittleEndian(s[52..]),
            MaxMountCount = BinaryPrimitives.ReadInt16LittleEndian(s[54..]),
            State = BinaryPrimitives.ReadUInt16LittleEndian(s[58..]),
            LastChecked = Time(s, 64, 0x274 + 3),
            FeatureCompat = BinaryPrimitives.ReadUInt32LittleEndian(s[92..]),
            FeatureIncompat = incompat,
            FeatureRoCompat = BinaryPrimitives.ReadUInt32LittleEndian(s[100..]),
            Uuid = new Guid(s.Slice(104, 16), bigEndian: true),
            VolumeName = CString(s.Slice(120, 16)),
            LastMountedOn = CString(s.Slice(136, 64)),
            JournalInode = BinaryPrimitives.ReadUInt32LittleEndian(s[224..]),
            ErrorCount = BinaryPrimitives.ReadUInt32LittleEndian(s[0x194..]),
        };
    }

    private static DateTime Time(ReadOnlySpan<byte> s, int offset, int hiOffset)
    {
        long seconds = BinaryPrimitives.ReadUInt32LittleEndian(s[offset..]);
        seconds |= (long)s[hiOffset] << 32;
        return seconds == 0 ? DateTime.MinValue : DateTime.UnixEpoch.AddSeconds(seconds);
    }

    private static string CString(ReadOnlySpan<byte> bytes)
    {
        int end = bytes.IndexOf((byte)0);
        if (end < 0)
        {
            end = bytes.Length;
        }

        return Encoding.UTF8.GetString(bytes[..end]);
    }
}
