using System.Runtime.Versioning;
using ExtDrive.Core.Ext;
using ExtDrive.Core.FileSystems;
using ExtDrive.Core.IO;
using ExtDrive.Core.Partitions;
using ExtDrive.Core.SquashFs;
using ExtDrive.Core.Windows;

namespace ExtDrive.Core.Volumes;

/// <summary>Where a file system lives: a partition of a physical disk or of an image file.</summary>
public sealed record VolumeSource
{
    /// <summary>Image file path, or null for a physical disk.</summary>
    public string? ImagePath { get; init; }

    /// <summary>Windows disk number (\\.\PhysicalDriveN), -1 for images.</summary>
    public int DiskNumber { get; init; } = -1;

    /// <summary>Offset of the file system from the start of the disk/image.</summary>
    public long Offset { get; init; }

    public long Length { get; init; }

    /// <summary>Partition number in the table, 0 when the file system covers the whole device.</summary>
    public int PartitionNumber { get; init; }

    public int SectorSize { get; init; } = 512;

    /// <summary>The disk holds the Windows system volume.</summary>
    public bool IsSystemDisk { get; init; }

    public bool IsImage => ImagePath is not null;

    /// <summary>Stable key: equal for the same partition between rescans.</summary>
    public string Key => IsImage ? $"img:{ImagePath}:{Offset}" : $"disk{DiskNumber}:{Offset}";

    public override string ToString() => IsImage
        ? $"{Path.GetFileName(ImagePath)}{(PartitionNumber > 0 ? $" #{PartitionNumber}" : string.Empty)}"
        : $"PhysicalDrive{DiskNumber}{(PartitionNumber > 0 ? $" #{PartitionNumber}" : string.Empty)}";
}

/// <summary>A partition found while scanning a device.</summary>
public sealed record ScannedPartition
{
    public required VolumeSource Source { get; init; }

    public PartitionEntry? Entry { get; init; }

    public required FsProbeResult Probe { get; init; }

    /// <summary>Drive letter Windows gave the partition (FAT boot partitions), if any.</summary>
    public string? WindowsDrive { get; init; }
}

/// <summary>A disk or image with its partitions.</summary>
public sealed record ScannedDevice
{
    public required string Title { get; init; }

    public string Subtitle { get; init; } = string.Empty;

    public long Size { get; init; }

    public PartitionScheme Scheme { get; init; }

    public WindowsDisk? Disk { get; init; }

    public string? ImagePath { get; init; }

    public IReadOnlyList<ScannedPartition> Partitions { get; init; } = [];

    /// <summary>Why the partitions could not be read (no rights, I/O error).</summary>
    public string? Error { get; init; }
}

/// <summary>Finds partitions and file systems on disks and images.</summary>
public static class DeviceScanner
{
    /// <summary>Partitions of an already opened device. A file system at offset 0 means "no partition table".</summary>
    public static (PartitionScheme Scheme, List<ScannedPartition> Partitions) ScanDevice(IBlockDevice device, Func<long, long, VolumeSource> source)
    {
        var whole = FsProbe.Probe(device);
        if (whole.Kind is FsKind.Ext2 or FsKind.Ext3 or FsKind.Ext4 or FsKind.SquashFs)
        {
            return (PartitionScheme.None, new List<ScannedPartition> { new() { Source = source(0, device.Length), Probe = whole } });
        }

        var entries = PartitionTable.Read(device, out var scheme);
        var result = new List<ScannedPartition>();
        foreach (var entry in entries)
        {
            FsProbeResult probe;
            try
            {
                using var window = new SubBlockDevice(device, entry.Offset, entry.Length);
                probe = FsProbe.Probe(window);
            }
            catch (IOException)
            {
                probe = new FsProbeResult();
            }

            var src = source(entry.Offset, entry.Length) with { PartitionNumber = entry.Number };
            result.Add(new ScannedPartition { Source = src, Entry = entry, Probe = probe });
        }

        if (result.Count == 0 && whole.Kind != FsKind.Unknown)
        {
            result.Add(new ScannedPartition { Source = source(0, device.Length), Probe = whole });
        }

        return (scheme, result);
    }

    public static ScannedDevice ScanImage(string path)
    {
        using var device = new FileBlockDevice(path, writable: false);
        var (scheme, partitions) = ScanDevice(device, (offset, length) => new VolumeSource
        {
            ImagePath = path,
            Offset = offset,
            Length = length,
        });
        return new ScannedDevice
        {
            Title = Path.GetFileName(path),
            Subtitle = path,
            Size = device.Length,
            Scheme = scheme,
            ImagePath = path,
            Partitions = partitions,
        };
    }

    [SupportedOSPlatform("windows")]
    public static IReadOnlyList<ScannedDevice> ScanDisks(bool includeInternal)
    {
        var disks = WindowsDisks.Enumerate().Where(d => includeInternal || (d.IsExternal && !d.IsSystem)).ToList();
        IReadOnlyList<WindowsVolume> volumes;
        try
        {
            volumes = WindowsDisks.EnumerateVolumes();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            volumes = [];
        }

        var result = new List<ScannedDevice>();
        foreach (var disk in disks)
        {
            var title = disk.Model.Length > 0 ? disk.Model : $"Disk {disk.Number}";
            try
            {
                using var device = WindowsDisks.OpenDisk(disk, writable: false);
                var (scheme, partitions) = ScanDevice(device, (offset, length) => new VolumeSource
                {
                    DiskNumber = disk.Number,
                    Offset = offset,
                    Length = length,
                    SectorSize = disk.SectorSize,
                    IsSystemDisk = disk.IsSystem,
                });
                var withLetters = partitions.Select(p => p with
                {
                    WindowsDrive = volumes.FirstOrDefault(v => v.DiskNumber == disk.Number && v.Offset == p.Source.Offset)?.DriveLetter,
                }).ToList();
                result.Add(new ScannedDevice
                {
                    Title = title,
                    Subtitle = disk.Path,
                    Size = disk.Size,
                    Scheme = scheme,
                    Disk = disk,
                    Partitions = withLetters,
                });
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                result.Add(new ScannedDevice { Title = title, Subtitle = disk.Path, Size = disk.Size, Disk = disk, Error = ex.Message });
            }
        }

        return result;
    }
}

/// <summary>How to open a volume.</summary>
public sealed record VolumeOpenOptions
{
    public bool ReadOnly { get; init; }

    public bool ReplayJournal { get; init; } = true;

    public uint DefaultUid { get; init; }

    public uint DefaultGid { get; init; }
}

/// <summary>An opened file system with everything that keeps it alive (device handle, Windows volume locks).</summary>
public sealed class OpenedVolume : IDisposable
{
    private readonly IDisposable? _lock;
    private readonly IBlockDevice _device;
    private bool _disposed;

    private OpenedVolume(VolumeSource source, IFileSystem fs, IBlockDevice device, IDisposable? volumeLock)
    {
        Source = source;
        FileSystem = fs;
        _device = device;
        _lock = volumeLock;
    }

    public VolumeSource Source { get; }

    public IFileSystem FileSystem { get; }

    public static OpenedVolume Open(VolumeSource source, VolumeOpenOptions options)
    {
        IBlockDevice? parent = null;
        IDisposable? volumeLock = null;
        try
        {
            var probeDevice = OpenParent(source, writable: false, out _);
            FsProbeResult probe;
            using (probeDevice)
            {
                using var window = new SubBlockDevice(probeDevice, source.Offset, source.Length);
                probe = FsProbe.Probe(window);
            }

            bool writable = !options.ReadOnly && probe.IsExt && !source.IsSystemDisk && (probe.Ext?.CanWrite ?? false);
            parent = OpenParent(source, writable, out volumeLock);
            var device = new SubBlockDevice(parent, source.Offset, source.Length);
            IFileSystem fs = probe.Kind switch
            {
                // lwext4 does not open inline_data, casefold, large_dir, ea_inode: ExtDrive's own reader, read-only.
                FsKind.Ext2 or FsKind.Ext3 or FsKind.Ext4 when probe.Ext is { NeedsManagedReader: true } => ExtReader.Open(device),
                FsKind.Ext2 or FsKind.Ext3 or FsKind.Ext4 => ExtFileSystem.Open(device, new ExtOpenOptions
                {
                    ReadOnly = !writable,
                    ReplayJournal = options.ReplayJournal,
                    DefaultUid = options.DefaultUid,
                    DefaultGid = options.DefaultGid,
                }),
                FsKind.SquashFs => SquashFsFileSystem.Open(device),
                FsKind.Unknown => throw new FsException(FsError.NotSupported, "No known file system was found on the partition."),
                _ => throw new FsException(FsError.NotSupported, $"{probe.KindName} is not supported: ExtDrive opens ext2/ext3/ext4 and SquashFS."),
            };
            return new OpenedVolume(source, fs, parent, volumeLock);
        }
        catch
        {
            parent?.Dispose();
            volumeLock?.Dispose();
            throw;
        }
    }

    /// <summary>The whole disk or image; for a writable disk the Windows volumes in the range are locked first.</summary>
    public static IBlockDevice OpenParent(VolumeSource source, bool writable, out IDisposable? volumeLock)
    {
        volumeLock = null;
        if (source.ImagePath is { } path)
        {
            return new FileBlockDevice(path, writable);
        }

        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("Physical disks are supported on Windows only.");
        }

        return OpenDisk(source, writable, out volumeLock);
    }

    [SupportedOSPlatform("windows")]
    private static WindowsDiskDevice OpenDisk(VolumeSource source, bool writable, out IDisposable? volumeLock)
    {
        volumeLock = null;
        var disk = WindowsDisks.Enumerate().FirstOrDefault(d => d.Number == source.DiskNumber)
            ?? throw new FsException(FsError.NotFound, $"Disk {source.DiskNumber} is not connected.");
        if (writable)
        {
            var lck = WindowsDisks.LockVolumes(disk.Number, source.Offset, source.Length);
            if (lck.Failed.Count > 0)
            {
                var names = string.Join(", ", lck.Failed.Select(v => v.DriveLetter ?? v.GuidPath));
                lck.Dispose();
                throw new FsException(FsError.Busy, $"Windows volume {names} on this partition is in use and cannot be locked.");
            }

            volumeLock = lck;
        }

        return WindowsDisks.OpenDisk(disk, writable);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        try
        {
            FileSystem.Dispose();
        }
        finally
        {
            try
            {
                _device.Flush();
            }
            catch (IOException)
            {
                // the device was removed: nothing more can be written
            }

            _device.Dispose();
            _lock?.Dispose();
        }
    }
}
