using System.Buffers.Binary;
using System.Security.Cryptography;
using ExtDrive.Core.FileSystems;
using ExtDrive.Core.IO;
using ExtDrive.Core.Partitions;
using ExtDrive.Core.Volumes;
using ExtDrive.Core.Windows;

namespace ExtDrive.Core.SquashFs;

/// <summary>Where an edited SquashFS image goes, and how large it may become there.</summary>
public sealed record SquashFsTarget
{
    public required VolumeSource Source { get; init; }

    /// <summary>The partition holding the image; null for an image file or a disk without a partition table.</summary>
    public PartitionEntry? Partition { get; init; }

    /// <summary>An image file that holds only the SquashFS: it is rewritten whole and may grow or shrink.</summary>
    public bool IsWholeFile { get; init; }

    /// <summary>Current room (the partition or file length).</summary>
    public long Length { get; init; }

    /// <summary>Largest image that can be written (with the partition grown into free space after it).</summary>
    public long MaxLength { get; init; }

    /// <summary>Start of the OpenWrt overlay kept inside the same partition, right after the SquashFS.</summary>
    public long? OverlayOffset { get; init; }

    /// <summary>"ext4" or "f2fs" when <see cref="OverlayOffset"/> is set.</summary>
    public string? OverlayKind { get; init; }

    /// <summary>Why the partition cannot grow (logical partition, no partition table...).</summary>
    public string? Limitation { get; init; }
}

public sealed record SquashFsApplyProgress(string Stage, long Done, long Total);

public sealed class SquashFsApplyResult
{
    public long OldBytesUsed { get; init; }

    public long NewBytesUsed { get; init; }

    /// <summary>Bytes written to the partition or file (the image with its padding).</summary>
    public long WrittenBytes { get; init; }

    /// <summary>Copy of the old image on the PC.</summary>
    public string? BackupPath { get; init; }

    public long? PartitionOldLength { get; init; }

    public long? PartitionNewLength { get; init; }

    public List<string> Warnings { get; } = [];
}

/// <summary>Writing failed after the old image was backed up: the partition may hold a half-written image.</summary>
public sealed class SquashFsApplyException(string message, string backupPath, Exception inner) : FsException(FsError.Io, message, inner)
{
    public string BackupPath { get; } = backupPath;
}

public sealed record SquashFsApplyOptions
{
    /// <summary>Folder for the copy of the old image; required.</summary>
    public required string BackupDirectory { get; init; }

    /// <summary>Folder for the new image while it is built; the system temp folder by default.</summary>
    public string? WorkDirectory { get; init; }
}

/// <summary>
/// Rebuilds an edited SquashFS image with the settings of the original and writes it back: in place when it fits,
/// growing the partition into free space after it when that is enough, otherwise refusing. An OpenWrt overlay kept in
/// the same partition after the image stays where it is (the new image is padded to end exactly where it starts).
/// </summary>
public static class SquashFsApply
{
    private const int OverlayAlign = 64 * 1024;
    private const int Chunk = 1 << 20;

    public static SquashFsTarget Analyze(VolumeSource source, long bytesUsed)
    {
        using var parent = OpenedVolume.OpenParent(source, writable: false, out _);
        return Analyze(parent, source, bytesUsed);
    }

    internal static SquashFsTarget Analyze(IBlockDevice parent, VolumeSource source, long bytesUsed)
    {
        var entries = PartitionTable.Read(parent, out var scheme);
        if (source.IsImage && source.Offset == 0 && scheme == PartitionScheme.None && source.Length == parent.Length)
        {
            long free = long.MaxValue / 4;
            try
            {
                free = new DriveInfo(Path.GetFullPath(source.ImagePath!)).AvailableFreeSpace;
            }
            catch (Exception e) when (e is IOException or ArgumentException or UnauthorizedAccessException)
            {
            }

            return new SquashFsTarget { Source = source, IsWholeFile = true, Length = parent.Length, MaxLength = parent.Length + free };
        }

        var partition = entries.FirstOrDefault(e => e.Offset == source.Offset);
        var overlay = DetectOverlay(parent, source, bytesUsed);
        if (overlay is { } o)
        {
            return new SquashFsTarget
            {
                Source = source,
                Partition = partition,
                Length = source.Length,
                MaxLength = o.Offset,
                OverlayOffset = o.Offset,
                OverlayKind = o.Kind,
            };
        }

        if (partition is null)
        {
            return new SquashFsTarget { Source = source, Length = source.Length, MaxLength = source.Length, Limitation = "The device has no partition table." };
        }

        long max = PartitionResizer.MaxLength(parent, partition, out var reason);
        return new SquashFsTarget { Source = source, Partition = partition, Length = source.Length, MaxLength = max, Limitation = reason };
    }

    /// <summary>OpenWrt (fstools) keeps the overlay in the rootfs partition at bytes_used rounded up to 64 KiB.</summary>
    private static (long Offset, string Kind)? DetectOverlay(IBlockDevice parent, VolumeSource source, long bytesUsed)
    {
        long offset = RoundUp(bytesUsed, OverlayAlign);
        if (offset + 2048 > source.Length || source.Offset + offset + 2048 > parent.Length)
        {
            return null;
        }

        var sb = parent.ReadBytes(source.Offset + offset + 1024, 1024);
        if (BinaryPrimitives.ReadUInt16LittleEndian(sb.AsSpan(56)) == 0xEF53)
        {
            return (offset, "ext4");
        }

        if (BinaryPrimitives.ReadUInt32LittleEndian(sb) == 0xF2F52010)
        {
            return (offset, "f2fs");
        }

        return null;
    }

    private static long RoundUp(long value, long align) => (value + align - 1) / align * align;

    /// <summary>
    /// Builds, checks and writes the edited image. The editor's image must not be used afterwards: close the volume
    /// and open it again.
    /// </summary>
    public static SquashFsApplyResult Apply(SquashFsEditor editor, VolumeSource source, SquashFsApplyOptions options,
        IProgress<SquashFsApplyProgress>? progress = null, CancellationToken ct = default)
    {
        var lower = editor.Lower;
        long oldBytesUsed = lower.BytesUsed;
        var target = Analyze(source, oldBytesUsed);
        var settings = lower.Settings.ForWriting(out var warning);

        Directory.CreateDirectory(options.BackupDirectory);
        var work = options.WorkDirectory ?? Path.GetTempPath();
        Directory.CreateDirectory(work);
        var temp = Path.Combine(work, $"ExtDrive-new-{Guid.NewGuid():N}.sqfs");
        try
        {
            // ---- build
            var tree = editor.BuildTree(ct);
            SquashFsWriter writer;
            var buildProgress = progress is null ? null : new Progress<SquashFsBuildProgress>(p => progress.Report(new SquashFsApplyProgress("build", p.BytesDone, p.BytesTotal)));
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
            {
                writer = SquashFsWriter.Write(tree, stream, settings, buildProgress, target.OverlayOffset ?? 0, ct);
            }

            if (target.OverlayOffset is { } overlay)
            {
                if (writer.BytesUsed > overlay)
                {
                    throw new FsException(FsError.NoSpace,
                        $"The new image ({writer.BytesUsed:N0} bytes) does not fit before the OpenWrt overlay ({target.OverlayKind}) that starts at {overlay:N0} bytes in the same partition. Moving the overlay is not supported yet.");
                }
            }
            else if (writer.BytesWritten > target.MaxLength)
            {
                string why = target.Limitation ?? (target.MaxLength > target.Length
                    ? $"The partition can grow only to {target.MaxLength:N0} bytes before the next partition."
                    : "There is no free space after the partition, and moving the next partition is not supported yet.");
                throw new FsException(FsError.NoSpace, $"The new image ({writer.BytesWritten:N0} bytes) does not fit into {target.Length:N0} bytes. {why}");
            }

            // ---- check the new image
            ct.ThrowIfCancellationRequested();
            progress?.Report(new SquashFsApplyProgress("verify", 0, 1));
            Verify(temp, tree, writer, ct);

            // ---- back up the old image
            var backup = Backup(source, target, oldBytesUsed, options.BackupDirectory, lower.Label, progress, ct);

            // ---- write (not cancellable from here on: a half-written image is worse than waiting)
            ct.ThrowIfCancellationRequested();
            var result = new SquashFsApplyResult
            {
                OldBytesUsed = oldBytesUsed,
                NewBytesUsed = writer.BytesUsed,
                WrittenBytes = writer.BytesWritten,
                BackupPath = backup,
                PartitionOldLength = target.Partition is not null && writer.BytesWritten > target.Length ? target.Length : null,
                PartitionNewLength = target.Partition is not null && writer.BytesWritten > target.Length ? writer.BytesWritten : null,
            };
            if (warning is not null)
            {
                result.Warnings.Add(warning);
            }

            result.Warnings.AddRange(writer.Warnings);
            try
            {
                if (target.IsWholeFile)
                {
                    WriteWholeFile(source.ImagePath!, temp, writer.BytesWritten, progress);
                }
                else
                {
                    WriteToDevice(source, target, temp, writer.BytesWritten, progress);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new SquashFsApplyException($"{ex.Message} The previous image is saved in {backup}.", backup, ex);
            }

            return result;
        }
        finally
        {
            try
            {
                File.Delete(temp);
            }
            catch (IOException)
            {
            }
        }
    }

    /// <summary>Opens the built image and compares every entry and file content with the tree.</summary>
    private static void Verify(string image, SquashTreeNode tree, SquashFsWriter writer, CancellationToken ct)
    {
        using var device = new FileBlockDevice(image, writable: false);
        using var fs = SquashFsFileSystem.Open(device);
        if (fs.BytesUsed != writer.BytesUsed)
        {
            throw new FsException(FsError.Corrupt, "The new image failed the check: wrong size in the superblock.");
        }

        foreach (var node in tree.Walk())
        {
            ct.ThrowIfCancellationRequested();
            var entry = fs.TryStat(node.Path) ?? throw new FsException(FsError.Corrupt, $"The new image failed the check: {node.Path} is missing.");
            if (entry.Type != node.Inode.Type || entry.Mode != (node.Inode.Mode & 0xFFF))
            {
                throw new FsException(FsError.Corrupt, $"The new image failed the check: {node.Path} has the wrong type or mode.");
            }

            if (node.IsDirectory && fs.List(node.Path).Count != node.Children.Count)
            {
                throw new FsException(FsError.Corrupt, $"The new image failed the check: {node.Path} lists the wrong entries.");
            }

            if (node.Inode.Type == FsEntryType.Symlink && fs.ReadLink(node.Path) != node.Inode.LinkTarget)
            {
                throw new FsException(FsError.Corrupt, $"The new image failed the check: {node.Path} has the wrong target.");
            }

            if (node.Inode.Type == FsEntryType.File)
            {
                using var h = fs.Open(node.Path, FileOpenMode.Read);
                using var s = new FileHandleStream(h);
                if (h.Length != node.Inode.Size || !SHA256.HashData(s).AsSpan().SequenceEqual(writer.ContentHashes[node.Inode]))
                {
                    throw new FsException(FsError.Corrupt, $"The new image failed the check: the content of {node.Path} differs.");
                }
            }
        }
    }

    private static string Backup(VolumeSource source, SquashFsTarget target, long oldBytesUsed, string directory, string label,
        IProgress<SquashFsApplyProgress>? progress, CancellationToken ct)
    {
        string name = string.IsNullOrWhiteSpace(label) ? "squashfs" : string.Concat(label.Split(Path.GetInvalidFileNameChars()));
        string stem = Path.Combine(directory, $"{name}-backup-{DateTime.Now:yyyyMMdd-HHmmss}");
        string path = stem + ".sqfs";
        for (int i = 2; File.Exists(path); i++)
        {
            path = $"{stem}-{i}.sqfs";
        }

        long length = Math.Min(RoundUp(oldBytesUsed, 4096), target.Length);
        using var parent = OpenedVolume.OpenParent(source, writable: false, out _);
        using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
        var buffer = new byte[Chunk];
        for (long done = 0; done < length;)
        {
            ct.ThrowIfCancellationRequested();
            int n = (int)Math.Min(buffer.Length, length - done);
            parent.Read(source.Offset + done, buffer.AsSpan(0, n));
            output.Write(buffer, 0, n);
            done += n;
            progress?.Report(new SquashFsApplyProgress("backup", done, length));
        }

        output.Flush(flushToDisk: true);
        return path;
    }

    private static void WriteWholeFile(string path, string image, long length, IProgress<SquashFsApplyProgress>? progress)
    {
        using (var input = new FileStream(image, FileMode.Open, FileAccess.Read))
        using (var output = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite))
        {
            var buffer = new byte[Chunk];
            long done = 0;
            int n;
            while ((n = input.Read(buffer, 0, buffer.Length)) > 0)
            {
                output.Write(buffer, 0, n);
                done += n;
                progress?.Report(new SquashFsApplyProgress("write", done, length));
            }

            output.SetLength(length);
            output.Flush(flushToDisk: true);
        }

        if (!HashFile(image, length).AsSpan().SequenceEqual(HashFile(path, length)))
        {
            throw new FsException(FsError.Io, "The written image reads back differently. Restore the backup copy.");
        }
    }

    private static void WriteToDevice(VolumeSource source, SquashFsTarget target, string image, long length, IProgress<SquashFsApplyProgress>? progress)
    {
        // Lock every Windows volume the new image will cover (the partition and, when it grows, the space after it).
        var range = source with { Length = Math.Max(source.Length, length) };
        using var parent = OpenedVolume.OpenParent(range, writable: true, out var volumeLock);
        try
        {
            if (source.Offset + length > parent.Length)
            {
                throw new FsException(FsError.NoSpace, "The new image does not fit on the device.");
            }

            var buffer = new byte[Chunk];
            using (var input = new FileStream(image, FileMode.Open, FileAccess.Read))
            {
                for (long done = 0; done < length;)
                {
                    int n = (int)Math.Min(buffer.Length, length - done);
                    input.ReadExactly(buffer, 0, n);
                    parent.Write(source.Offset + done, buffer.AsSpan(0, n));
                    done += n;
                    progress?.Report(new SquashFsApplyProgress("write", done, length));
                }
            }

            parent.Flush();

            // Read back what was written.
            using var expected = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            using var actual = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            using (var input = new FileStream(image, FileMode.Open, FileAccess.Read))
            {
                var check = new byte[Chunk];
                for (long done = 0; done < length;)
                {
                    int n = (int)Math.Min(buffer.Length, length - done);
                    input.ReadExactly(buffer, 0, n);
                    expected.AppendData(buffer, 0, n);
                    parent.Read(source.Offset + done, check.AsSpan(0, n));
                    actual.AppendData(check, 0, n);
                    done += n;
                    progress?.Report(new SquashFsApplyProgress("check", done, length));
                }
            }

            if (!expected.GetHashAndReset().AsSpan().SequenceEqual(actual.GetHashAndReset()))
            {
                throw new FsException(FsError.Io, "The written image reads back differently. Restore the backup copy.");
            }

            if (length > target.Length && target.Partition is not null)
            {
                progress?.Report(new SquashFsApplyProgress("partition", 0, 1));
                PartitionResizer.Resize(parent, target.Partition, length);
                if (OperatingSystem.IsWindows() && parent is WindowsDiskDevice disk)
                {
                    disk.UpdateProperties();
                }
            }
        }
        finally
        {
            volumeLock?.Dispose();
        }
    }

    private static byte[] HashFile(string path, long length)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var buffer = new byte[Chunk];
        for (long done = 0; done < length;)
        {
            int n = f.Read(buffer, 0, (int)Math.Min(buffer.Length, length - done));
            if (n == 0)
            {
                break;
            }

            hash.AppendData(buffer, 0, n);
            done += n;
        }

        return hash.GetHashAndReset();
    }
}
