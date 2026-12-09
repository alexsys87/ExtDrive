using ExtDrive.Core.Compression;
using ExtDrive.Core.FileSystems;

namespace ExtDrive.Core.SquashFs;

/// <summary>SquashFS compressor ids as stored in the superblock.</summary>
public enum SquashFsCompressor
{
    Gzip = 1,
    Lzma = 2,
    Lzo = 3,
    Xz = 4,
    Lz4 = 5,
    Zstd = 6,
}

/// <summary>How a SquashFS image is (or will be) built: compressor, its options, block size and flags.</summary>
public sealed record SquashFsSettings
{
    public const int FlagNoFragments = 0x0010;
    public const int FlagAlwaysFragments = 0x0020;
    public const int FlagDuplicates = 0x0040;
    public const int FlagExportable = 0x0080;
    public const int FlagNoXattrs = 0x0200;
    public const int FlagCompressorOptions = 0x0400;

    public SquashFsCompressor Compressor { get; init; } = SquashFsCompressor.Xz;

    /// <summary>Data block size: a power of two between 4 KiB and 1 MiB.</summary>
    public int BlockSize { get; init; } = 128 * 1024;

    /// <summary>Superblock flags of the original image (only the layout-relevant ones are honoured).</summary>
    public int Flags { get; init; } = FlagDuplicates | FlagExportable;

    /// <summary>Creation time of the original image (Unix seconds).</summary>
    public uint MkfsTime { get; init; }

    public int GzipLevel { get; init; } = 9;
    public int ZstdLevel { get; init; } = 15;

    /// <summary>XZ dictionary size; 0 means "same as the block size".</summary>
    public int XzDictionarySize { get; init; }

    public IReadOnlyList<BcjFilter> XzFilters { get; init; } = [];

    /// <summary>XZ effort: 0 = fast, 1 = normal, 2 = maximum.</summary>
    public int XzEffort { get; init; } = 2;

    public bool NoFragments => (Flags & FlagNoFragments) != 0;
    public bool Deduplicate => (Flags & FlagDuplicates) != 0;
    public bool Exportable => (Flags & FlagExportable) != 0;
    public bool StoreXattrs => (Flags & FlagNoXattrs) == 0;

    /// <summary>
    /// Settings the writer can produce that match these as closely as possible. Legacy LZMA cannot be
    /// written (the kernel dropped it long ago in favour of xz), so it becomes xz and a warning is returned.
    /// </summary>
    public SquashFsSettings ForWriting(out string? warning)
    {
        warning = null;
        var s = this with { XzFilters = XzFilters.Where(Bcj.IsSupported).ToArray() };
        if (Compressor == SquashFsCompressor.Lzma)
        {
            warning = "The image uses the legacy LZMA compressor, which cannot be written; it will be rebuilt with XZ. Make sure the target kernel supports SquashFS XZ.";
            s = s with { Compressor = SquashFsCompressor.Xz, XzDictionarySize = 0 };
        }

        if (s.Compressor == SquashFsCompressor.Xz && s.XzDictionarySize == s.BlockSize)
        {
            s = s with { XzDictionarySize = 0 };
        }

        return s;
    }

    public void Validate()
    {
        if (BlockSize < 4096 || BlockSize > 1 << 20 || (BlockSize & (BlockSize - 1)) != 0)
        {
            throw new FsException(FsError.NotSupported, "The SquashFS block size must be a power of two between 4 KiB and 1 MiB.");
        }

        if (!Enum.IsDefined(Compressor) || Compressor == SquashFsCompressor.Lzma)
        {
            throw new FsException(FsError.NotSupported, $"Writing SquashFS with the {Compressor} compressor is not supported.");
        }

        if (XzDictionarySize != 0 && (XzDictionarySize < 8192 || XzDictionarySize > BlockSize))
        {
            throw new FsException(FsError.NotSupported, "The XZ dictionary size must be between 8 KiB and the block size.");
        }
    }

    /// <summary>BCJ filters recorded in the XZ compressor options.</summary>
    public static BcjFilter[] XzFiltersFromFlags(uint flags)
    {
        var list = new List<BcjFilter>();
        foreach (BcjFilter f in Enum.GetValues<BcjFilter>())
        {
            if ((flags & (uint)XzFilterFlag(f)) != 0)
            {
                list.Add(f);
            }
        }

        return [.. list];
    }

    /// <summary>XZ compressor option flag for each BCJ filter.</summary>
    public static int XzFilterFlag(BcjFilter f) => f switch
    {
        BcjFilter.X86 => 1,
        BcjFilter.PowerPc => 2,
        BcjFilter.Ia64 => 4,
        BcjFilter.Arm => 8,
        BcjFilter.ArmThumb => 16,
        BcjFilter.Sparc => 32,
        BcjFilter.Arm64 => 64,
        BcjFilter.RiscV => 128,
        _ => 0,
    };

    internal IBlockEncoder CreateEncoder() => Compressor switch
    {
        SquashFsCompressor.Gzip => new ZlibEncoder(GzipLevel),
        SquashFsCompressor.Xz => new XzEncoder(XzDictionarySize > 0 ? XzDictionarySize : BlockSize, XzFilters, LzmaEncoderSettings.FromEffort(XzEffort)),
        SquashFsCompressor.Lz4 => new Lz4Encoder(),
        SquashFsCompressor.Lzo => new LzoEncoder(),
        SquashFsCompressor.Zstd => new ZstdEncoder(ZstdLevel),
        _ => throw new FsException(FsError.NotSupported, $"Writing SquashFS with the {Compressor} compressor is not supported."),
    };

    /// <summary>
    /// Encoder for metadata blocks. mksquashfs compresses them with an 8 KiB dictionary and no BCJ
    /// filters, which keeps every stream within the limits the kernel derives from the superblock.
    /// </summary>
    internal IBlockEncoder CreateMetadataEncoder() => Compressor == SquashFsCompressor.Xz
        ? new XzEncoder(8192, null, LzmaEncoderSettings.FromEffort(XzEffort))
        : CreateEncoder();
}

/// <summary>Progress of a SquashFS build.</summary>
public sealed record SquashFsBuildProgress(string Stage, long BytesDone, long BytesTotal, string? CurrentPath = null);
