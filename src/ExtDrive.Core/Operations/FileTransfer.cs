using System.Buffers;
using ExtDrive.Core.FileSystems;

namespace ExtDrive.Core.Operations;

public enum ConflictChoice
{
    Overwrite,
    Skip,
    Cancel,
}

/// <summary>Progress of a copy/delete operation.</summary>
public sealed record TransferProgress(string CurrentPath, int ItemsDone, int ItemsTotal, long BytesDone, long BytesTotal)
{
    public double Fraction => BytesTotal > 0 ? Math.Clamp((double)BytesDone / BytesTotal, 0, 1)
        : ItemsTotal > 0 ? Math.Clamp((double)ItemsDone / ItemsTotal, 0, 1) : 0;
}

/// <summary>What happened during a transfer.</summary>
public sealed class TransferReport
{
    public int Files { get; set; }

    public int Directories { get; set; }

    public long Bytes { get; set; }

    public List<string> Skipped { get; } = [];

    public List<string> Errors { get; } = [];
}

/// <summary>
/// Copies between Windows and a Linux file system and inside file systems. Runs synchronously: call from a
/// background task. A conflict callback decides about existing targets ("apply to all" is up to the caller).
/// </summary>
public sealed class FileTransfer
{
    private const int BufferSize = 1 << 20;

    private readonly IProgress<TransferProgress>? _progress;
    private readonly CancellationToken _cancel;
    private readonly Func<string, ConflictChoice> _conflict;
    private int _itemsDone;
    private int _itemsTotal;
    private long _bytesDone;
    private long _bytesTotal;

    public FileTransfer(Func<string, ConflictChoice>? onConflict = null, IProgress<TransferProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        _conflict = onConflict ?? (_ => ConflictChoice.Skip);
        _progress = progress;
        _cancel = cancellationToken;
    }

    public TransferReport Report { get; } = new();

    /// <summary>Owner given to imported files (null keeps the file system default).</summary>
    public (uint Uid, uint Gid)? ImportOwner { get; init; }

    private void Step(string path, long bytes = 0, int items = 0)
    {
        _cancel.ThrowIfCancellationRequested();
        _bytesDone += bytes;
        _itemsDone += items;
        _progress?.Report(new TransferProgress(path, _itemsDone, _itemsTotal, _bytesDone, _bytesTotal));
    }

    // ------------------------------------------------------------------ Windows → Linux

    /// <summary>Copies Windows files and folders into <paramref name="targetDirectory"/>.</summary>
    public void Import(IFileSystem fs, IEnumerable<string> windowsPaths, string targetDirectory)
    {
        var sources = windowsPaths.ToList();
        foreach (var path in sources)
        {
            CountWindows(path);
        }

        foreach (var path in sources)
        {
            var name = Path.GetFileName(path.TrimEnd('\\', '/'));
            ImportItem(fs, path, FsPath.Combine(targetDirectory, name));
        }
    }

    private void CountWindows(string path)
    {
        if (Directory.Exists(path))
        {
            _itemsTotal++;
            foreach (var file in SafeEnumerate(path))
            {
                _itemsTotal++;
                if (File.Exists(file))
                {
                    _bytesTotal += new FileInfo(file).Length;
                }
            }
        }
        else if (File.Exists(path))
        {
            _itemsTotal++;
            _bytesTotal += new FileInfo(path).Length;
        }
    }

    private static IEnumerable<string> SafeEnumerate(string directory)
    {
        try
        {
            return Directory.EnumerateFileSystemEntries(directory, "*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = 0 });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private void ImportItem(IFileSystem fs, string source, string target)
    {
        if (!FsPath.IsValidName(FsPath.GetName(target)))
        {
            Report.Skipped.Add(source);
            return;
        }

        try
        {
            if (Directory.Exists(source))
            {
                var existing = fs.TryStat(target);
                if (existing is null)
                {
                    fs.CreateDirectory(target);
                    ApplyOwner(fs, target);
                }
                else if (!existing.IsDirectory)
                {
                    if (!ResolveConflict(fs, existing))
                    {
                        Report.Skipped.Add(source);
                        return;
                    }

                    fs.CreateDirectory(target);
                    ApplyOwner(fs, target);
                }

                Report.Directories++;
                Step(target, items: 1);
                IEnumerable<string> children;
                try
                {
                    children = Directory.EnumerateFileSystemEntries(source).ToList();
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Report.Errors.Add($"{source}: {ex.Message}");
                    return;
                }

                foreach (var child in children)
                {
                    ImportItem(fs, child, FsPath.Combine(target, Path.GetFileName(child)));
                }

                return;
            }

            var info = new FileInfo(source);
            var current = fs.TryStat(target);
            if (current is not null && !ResolveConflict(fs, current))
            {
                Report.Skipped.Add(source);
                Step(target, info.Length, 1);
                return;
            }

            using (var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1, FileOptions.SequentialScan))
            using (var output = fs.Open(target, FileOpenMode.CreateOrTruncate))
            {
                CopyStream(input, output, target);
            }

            ApplyOwner(fs, target);
            fs.SetTimes(target, info.LastAccessTimeUtc, info.LastWriteTimeUtc);
            Report.Files++;
            Report.Bytes += info.Length;
            Step(target, items: 1);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (ex is FsException { Error: FsError.NoSpace or FsError.ReadOnly })
            {
                throw;
            }

            Report.Errors.Add($"{source}: {ex.Message}");
        }
    }

    private void ApplyOwner(IFileSystem fs, string path)
    {
        if (ImportOwner is { } owner)
        {
            fs.SetOwner(path, owner.Uid, owner.Gid);
        }
    }

    /// <summary>True when the existing target was removed and may be replaced.</summary>
    private bool ResolveConflict(IFileSystem fs, FsEntry existing)
    {
        switch (_conflict(existing.Path))
        {
            case ConflictChoice.Overwrite:
                if (existing.IsDirectory)
                {
                    fs.DeleteDirectory(existing.Path, recursive: true);
                }
                else
                {
                    fs.DeleteFile(existing.Path);
                }

                return true;
            case ConflictChoice.Cancel:
                throw new OperationCanceledException();
            default:
                return false;
        }
    }

    private void CopyStream(Stream input, IFileHandle output, string path)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        try
        {
            long position = 0;
            int n;
            while ((n = input.Read(buffer, 0, BufferSize)) > 0)
            {
                output.Write(position, buffer.AsSpan(0, n));
                position += n;
                Step(path, n);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    // ------------------------------------------------------------------ Linux → Windows

    /// <summary>Copies entries of a Linux file system into a Windows folder.</summary>
    public void Export(IFileSystem fs, IEnumerable<string> paths, string windowsDirectory)
    {
        var sources = paths.Select(FsPath.Normalize).ToList();
        foreach (var path in sources)
        {
            CountLinux(fs, path);
        }

        Directory.CreateDirectory(windowsDirectory);
        foreach (var path in sources)
        {
            ExportItem(fs, path, Path.Combine(windowsDirectory, WindowsName(FsPath.GetName(path))));
        }
    }

    private void CountLinux(IFileSystem fs, string path)
    {
        var entry = fs.TryStat(path);
        if (entry is null)
        {
            return;
        }

        _itemsTotal++;
        if (entry.IsFile)
        {
            _bytesTotal += entry.Size;
        }
        else if (entry.IsDirectory)
        {
            foreach (var child in fs.List(path))
            {
                _cancel.ThrowIfCancellationRequested();
                CountLinux(fs, child.Path);
            }
        }
    }

    /// <summary>A Linux name made valid on Windows: forbidden characters become '_'.</summary>
    public static string WindowsName(string name)
    {
        var chars = name.ToCharArray();
        for (int i = 0; i < chars.Length; i++)
        {
            if (chars[i] < 32 || "<>:\"/\\|?*".Contains(chars[i]))
            {
                chars[i] = '_';
            }
        }

        var result = new string(chars).TrimEnd(' ', '.');
        return result.Length == 0 ? "_" : result;
    }

    private void ExportItem(IFileSystem fs, string path, string target)
    {
        try
        {
            var entry = fs.Stat(path);
            switch (entry.Type)
            {
                case FsEntryType.Directory:
                    Directory.CreateDirectory(target);
                    Report.Directories++;
                    Step(path, items: 1);
                    foreach (var child in fs.List(path))
                    {
                        ExportItem(fs, child.Path, Path.Combine(target, WindowsName(child.Name)));
                    }

                    TrySetTime(() => Directory.SetLastWriteTimeUtc(target, entry.ModifiedUtc));
                    break;

                case FsEntryType.File:
                    if (File.Exists(target) && _conflict(target) is var choice && choice != ConflictChoice.Overwrite)
                    {
                        if (choice == ConflictChoice.Cancel)
                        {
                            throw new OperationCanceledException();
                        }

                        Report.Skipped.Add(path);
                        Step(path, entry.Size, 1);
                        return;
                    }

                    using (var input = fs.Open(path, FileOpenMode.Read))
                    using (var output = new FileStream(target, FileMode.Create, FileAccess.Write, FileShare.None, 1))
                    {
                        CopyOut(input, output, path);
                    }

                    TrySetTime(() => File.SetLastWriteTimeUtc(target, entry.ModifiedUtc));
                    Report.Files++;
                    Report.Bytes += entry.Size;
                    Step(path, items: 1);
                    break;

                default:
                    // Symbolic links and device nodes have no Windows equivalent worth creating.
                    Report.Skipped.Add(path);
                    Step(path, items: 1);
                    break;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Report.Errors.Add($"{path}: {ex.Message}");
        }
    }

    private static void TrySetTime(Action set)
    {
        try
        {
            set();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
        }
    }

    private void CopyOut(IFileHandle input, Stream output, string path)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        try
        {
            long position = 0;
            int n;
            while ((n = input.Read(position, buffer.AsSpan(0, BufferSize))) > 0)
            {
                output.Write(buffer, 0, n);
                position += n;
                Step(path, n);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    // ------------------------------------------------------------------ Linux → Linux

    /// <summary>
    /// Copies entries (with permissions, owners, times and symlinks) from one file system to a directory of
    /// another or the same one.
    /// </summary>
    public void Copy(IFileSystem source, IEnumerable<string> paths, IFileSystem target, string targetDirectory)
    {
        var sources = paths.Select(FsPath.Normalize).ToList();
        targetDirectory = FsPath.Normalize(targetDirectory);
        foreach (var path in sources)
        {
            if (ReferenceEquals(source, target) && FsPath.IsSameOrInside(targetDirectory, path) && source.TryStat(path)?.IsDirectory == true)
            {
                throw new FsException(FsError.InvalidName, $"{path} cannot be copied into itself.");
            }

            CountLinux(source, path);
        }

        foreach (var path in sources)
        {
            string name = FsPath.GetName(path);
            string destination = FsPath.Combine(targetDirectory, name);
            if (ReferenceEquals(source, target) && destination == path)
            {
                destination = FreeName(target, targetDirectory, name);
            }

            CopyItem(source, path, target, destination);
        }
    }

    /// <summary>"name (2)", "name (3)"... for a copy into the same directory.</summary>
    public static string FreeName(IFileSystem fs, string directory, string name)
    {
        string stem = name;
        string ext = string.Empty;
        int dot = name.LastIndexOf('.');
        if (dot > 0)
        {
            stem = name[..dot];
            ext = name[dot..];
        }

        for (int i = 2; ; i++)
        {
            var candidate = FsPath.Combine(directory, $"{stem} ({i}){ext}");
            if (fs.TryStat(candidate) is null)
            {
                return candidate;
            }
        }
    }

    private void CopyItem(IFileSystem source, string path, IFileSystem target, string destination)
    {
        try
        {
            var entry = source.Stat(path);
            var existing = target.TryStat(destination);
            if (existing is not null && !(entry.IsDirectory && existing.IsDirectory) && !ResolveConflict(target, existing))
            {
                Report.Skipped.Add(path);
                Step(path, entry.IsFile ? entry.Size : 0, 1);
                return;
            }

            switch (entry.Type)
            {
                case FsEntryType.Directory:
                    if (target.TryStat(destination) is null)
                    {
                        target.CreateDirectory(destination);
                    }

                    Report.Directories++;
                    Step(path, items: 1);
                    foreach (var child in source.List(path))
                    {
                        CopyItem(source, child.Path, target, FsPath.Combine(destination, child.Name));
                    }

                    break;

                case FsEntryType.File:
                    using (var input = source.Open(path, FileOpenMode.Read))
                    using (var output = target.Open(destination, FileOpenMode.CreateOrTruncate))
                    {
                        byte[] buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
                        try
                        {
                            long position = 0;
                            int n;
                            while ((n = input.Read(position, buffer.AsSpan(0, BufferSize))) > 0)
                            {
                                output.Write(position, buffer.AsSpan(0, n));
                                position += n;
                                Step(path, n);
                            }
                        }
                        finally
                        {
                            ArrayPool<byte>.Shared.Return(buffer);
                        }
                    }

                    Report.Files++;
                    Report.Bytes += entry.Size;
                    Step(path, items: 1);
                    break;

                case FsEntryType.Symlink:
                    target.CreateSymlink(destination, source.ReadLink(path));
                    Report.Files++;
                    Step(path, items: 1);
                    break;

                default:
                    Report.Skipped.Add(path);
                    Step(path, items: 1);
                    return;
            }

            target.SetOwner(destination, entry.Uid, entry.Gid);
            if (!entry.IsSymlink)
            {
                target.SetMode(destination, entry.Mode);
                target.SetTimes(destination, entry.AccessedUtc, entry.ModifiedUtc);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (ex is FsException { Error: FsError.NoSpace or FsError.ReadOnly })
            {
                throw;
            }

            Report.Errors.Add($"{path}: {ex.Message}");
        }
    }

    // ------------------------------------------------------------------ delete

    public void Delete(IFileSystem fs, IEnumerable<string> paths)
    {
        var list = paths.Select(FsPath.Normalize).ToList();
        _itemsTotal = list.Count;
        foreach (var path in list)
        {
            try
            {
                var entry = fs.Stat(path);
                if (entry.IsDirectory)
                {
                    fs.DeleteDirectory(path, recursive: true);
                    Report.Directories++;
                }
                else
                {
                    fs.DeleteFile(path);
                    Report.Files++;
                }
            }
            catch (FsException ex) when (ex.Error != FsError.ReadOnly)
            {
                Report.Errors.Add($"{path}: {ex.Message}");
            }

            Step(path, items: 1);
        }
    }
}
