using System.Buffers;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using ExtDrive.Core.FileSystems;
using Fsp;
using FileInfo = Fsp.Interop.FileInfo;
using VolumeInfo = Fsp.Interop.VolumeInfo;

namespace ExtDrive.Mount;

/// <summary>
/// WinFsp callbacks on top of an ExtDrive <see cref="IFileSystem"/> (ext2/3/4 or SquashFS). Callbacks run on
/// WinFsp's dispatcher threads; the file system serializes them.
/// <para>
/// All opens of one path share one file handle (lwext4 caches the size in its handle). Symbolic links are followed
/// for reading; nothing reached through a symlinked directory can be deleted, so deleting a link in Explorer
/// never deletes what it points to.
/// </para>
/// </summary>
internal sealed class WinFspFileSystem(IFileSystem fs, string volumeLabel) : FileSystemBase
{
    private const uint FileAttributeReadOnly = 0x1;
    private const uint FileAttributeDirectory = 0x10;
    private const uint FileAttributeArchive = 0x20;
    private const uint FileAttributeReparsePoint = 0x400;
    private const int MaxSymlinkDepth = 16;

    private static readonly byte[] DefaultSecurity = Sddl("O:BAG:BAD:P(A;;FA;;;SY)(A;;FA;;;BA)(A;;FA;;;WD)");

    private readonly object _gate = new();
    private readonly Dictionary<string, SharedFile> _files = new(StringComparer.Ordinal);
    private readonly HashSet<Node> _nodes = [];

    private static byte[] Sddl(string sddl)
    {
        var sd = new RawSecurityDescriptor(sddl);
        var bytes = new byte[sd.BinaryLength];
        sd.GetBinaryForm(bytes, 0);
        return bytes;
    }

    /// <summary>Errors of callbacks, for the log.</summary>
    public event EventHandler<Exception>? OperationFailed;

    /// <summary>One open of a file or directory.</summary>
    private sealed class Node
    {
        /// <summary>Path as Windows sees it (may contain symlinks).</summary>
        public required string Path { get; set; }

        /// <summary>Path with symlinks resolved.</summary>
        public required string RealPath { get; set; }

        public required bool IsDirectory { get; init; }

        /// <summary>Reached through a symlinked directory: read only.</summary>
        public bool ThroughLink { get; init; }

        public SharedFile? File { get; set; }
    }

    /// <summary>The file handle shared by all opens of a path.</summary>
    private sealed class SharedFile(IFileHandle handle)
    {
        public IFileHandle Handle { get; } = handle;

        public int References { get; set; } = 1;
    }

    public override int Init(object host0)
    {
        var host = (FileSystemHost)host0;
        host.SectorSize = 4096;
        host.SectorsPerAllocationUnit = 1;
        host.MaxComponentLength = 255;
        host.VolumeCreationTime = (ulong)DateTime.UtcNow.ToFileTimeUtc();
        host.VolumeSerialNumber = (uint)(host.VolumeCreationTime / (10000 * 1000));
        host.CaseSensitiveSearch = true;
        host.CasePreservedNames = true;
        host.UnicodeOnDisk = true;
        host.PersistentAcls = false;
        host.PostCleanupWhenModifiedOnly = true;
        host.PassQueryDirectoryPattern = false;
        host.FileInfoTimeout = 1000;
        return STATUS_SUCCESS;
    }

    public override int ExceptionHandler(Exception ex)
    {
        OperationFailed?.Invoke(this, ex);
        return StatusOf(ex);
    }

    internal static int StatusOf(Exception ex) => ex switch
    {
        FsException f => f.Error switch
        {
            FsError.NotFound => STATUS_OBJECT_NAME_NOT_FOUND,
            FsError.AlreadyExists => STATUS_OBJECT_NAME_COLLISION,
            FsError.NotEmpty => STATUS_DIRECTORY_NOT_EMPTY,
            FsError.NotDirectory => STATUS_NOT_A_DIRECTORY,
            FsError.IsDirectory => STATUS_FILE_IS_A_DIRECTORY,
            FsError.ReadOnly => STATUS_MEDIA_WRITE_PROTECTED,
            FsError.NoSpace => STATUS_DISK_FULL,
            FsError.InvalidName => STATUS_OBJECT_NAME_INVALID,
            FsError.NotSupported => STATUS_NOT_SUPPORTED,
            FsError.AccessDenied => STATUS_ACCESS_DENIED,
            FsError.Busy => STATUS_SHARING_VIOLATION,
            _ => STATUS_IO_DEVICE_ERROR,
        },
        UnauthorizedAccessException => STATUS_ACCESS_DENIED,
        ObjectDisposedException => STATUS_DEVICE_NOT_CONNECTED,
        _ => STATUS_IO_DEVICE_ERROR,
    };

    private int Run(Action action)
    {
        try
        {
            lock (_gate)
            {
                action();
            }

            return STATUS_SUCCESS;
        }
        catch (Exception ex)
        {
            if (ex is not FsException { Error: FsError.NotFound or FsError.AlreadyExists or FsError.NotEmpty })
            {
                OperationFailed?.Invoke(this, ex);
            }

            return StatusOf(ex);
        }
    }

    private static string ToLinux(string fileName) => FsPath.Normalize(fileName.Replace('\\', '/'));

    // ------------------------------------------------------------------ symlinks

    /// <summary>The entry at a Windows path, following symlinks in every component (and in the last one if asked).</summary>
    private (FsEntry Entry, string RealPath, bool ThroughLink)? Resolve(string path, bool followLast)
    {
        var direct = fs.TryStat(path);
        if (direct is not null && (!followLast || !direct.IsSymlink))
        {
            return (direct, path, false);
        }

        string current = FsPath.Root;
        bool throughLink = false;
        FsEntry entry = fs.Stat(FsPath.Root);
        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        int depth = 0;
        for (int i = 0; i < parts.Length; i++)
        {
            string next = FsPath.Combine(current, parts[i]);
            var child = fs.TryStat(next);
            if (child is null)
            {
                return null;
            }

            bool last = i == parts.Length - 1;
            while (child.IsSymlink && (!last || followLast))
            {
                if (++depth > MaxSymlinkDepth)
                {
                    return null;
                }

                string target = fs.ReadLink(next);
                next = target.StartsWith('/') ? FsPath.Normalize(target) : FsPath.Normalize(FsPath.Combine(current, target));
                child = fs.TryStat(next);
                if (child is null)
                {
                    return null;
                }

                if (!last)
                {
                    throughLink = true;
                }
            }

            current = next;
            entry = child;
        }

        return (entry, current, throughLink);
    }

    // ------------------------------------------------------------------ file info

    private FileInfo InfoOf(FsEntry entry, long? length = null)
    {
        bool directory = entry.IsDirectory;
        ulong size = directory ? 0 : (ulong)Math.Max(0, length ?? entry.Size);
        uint attributes = directory ? FileAttributeDirectory : FileAttributeArchive;
        if (fs.IsReadOnly && !directory)
        {
            attributes |= FileAttributeReadOnly;
        }

        ulong unit = (ulong)Math.Max(512, fs.BlockSize);
        return new FileInfo
        {
            FileAttributes = attributes,
            FileSize = size,
            AllocationSize = (size + unit - 1) / unit * unit,
            CreationTime = ToFileTime(entry.ChangedUtc < entry.ModifiedUtc ? entry.ChangedUtc : entry.ModifiedUtc),
            LastAccessTime = ToFileTime(entry.AccessedUtc),
            LastWriteTime = ToFileTime(entry.ModifiedUtc),
            ChangeTime = ToFileTime(entry.ChangedUtc),
            IndexNumber = entry.Inode,
            HardLinks = 0,
        };
    }

    private FileInfo InfoOf(Node node)
    {
        var entry = fs.TryStat(node.RealPath);
        if (entry is null)
        {
            return default;
        }

        return InfoOf(entry, node.File?.Handle.Length);
    }

    private static ulong ToFileTime(DateTime utc)
    {
        if (utc <= DateTime.UnixEpoch)
        {
            utc = DateTime.UnixEpoch;
        }

        return (ulong)DateTime.SpecifyKind(utc, DateTimeKind.Utc).ToFileTimeUtc();
    }

    // ------------------------------------------------------------------ volume

    public override int GetVolumeInfo(out VolumeInfo volumeInfo)
    {
        var info = default(VolumeInfo);
        int status = Run(() =>
        {
            info.TotalSize = (ulong)Math.Max(0, fs.TotalBytes);
            info.FreeSize = (ulong)Math.Max(0, fs.FreeBytes);
            info.SetVolumeLabel(volumeLabel);
        });
        volumeInfo = info;
        return status;
    }

    public override int SetVolumeLabel(string volumeLabel, out VolumeInfo volumeInfo)
    {
        volumeInfo = default;
        return STATUS_ACCESS_DENIED;
    }

    public override int GetSecurityByName(string fileName, out uint fileAttributes, ref byte[] securityDescriptor)
    {
        uint attributes = 0;
        int status = Run(() =>
        {
            var resolved = Resolve(ToLinux(fileName), followLast: true) ?? throw new FsException(FsError.NotFound, fileName);
            attributes = InfoOf(resolved.Entry).FileAttributes;
        });
        fileAttributes = attributes;
        if (status == STATUS_SUCCESS && securityDescriptor is not null)
        {
            securityDescriptor = DefaultSecurity;
        }

        return status;
    }

    // ------------------------------------------------------------------ open / create / close

    private Node NewNode(string path, string realPath, bool directory, bool throughLink)
    {
        var node = new Node { Path = path, RealPath = realPath, IsDirectory = directory, ThroughLink = throughLink };
        if (!directory)
        {
            if (_files.TryGetValue(realPath, out var shared))
            {
                shared.References++;
            }
            else
            {
                var mode = fs.IsReadOnly || throughLink ? FileOpenMode.Read : FileOpenMode.ReadWrite;
                shared = new SharedFile(fs.Open(realPath, mode));
                _files[realPath] = shared;
            }

            node.File = shared;
        }

        _nodes.Add(node);
        return node;
    }

    private void Release(Node node)
    {
        _nodes.Remove(node);
        if (node.File is { } shared)
        {
            node.File = null;
            if (--shared.References == 0)
            {
                _files.Remove(node.RealPath);
                shared.Handle.Dispose();
            }
        }
    }

    public override int Create(string fileName, uint createOptions, uint grantedAccess, uint fileAttributes, byte[] securityDescriptor,
        ulong allocationSize, out object fileNode, out object fileDesc, out FileInfo fileInfo, out string normalizedName)
    {
        Node? node = null;
        FileInfo info = default;
        string path = ToLinux(fileName);
        int status = Run(() =>
        {
            if (fs.IsReadOnly)
            {
                throw new FsException(FsError.ReadOnly, fileName);
            }

            if (fs.TryStat(path) is not null)
            {
                throw new FsException(FsError.AlreadyExists, fileName);
            }

            var parent = Resolve(FsPath.GetParent(path), followLast: true) ?? throw new FsException(FsError.NotFound, fileName);
            if (parent.ThroughLink || !parent.Entry.IsDirectory)
            {
                throw new FsException(parent.ThroughLink ? FsError.AccessDenied : FsError.NotDirectory, fileName);
            }

            string real = FsPath.Combine(parent.RealPath, FsPath.GetName(path));
            bool directory = (createOptions & FILE_DIRECTORY_FILE) != 0;
            if (directory)
            {
                fs.CreateDirectory(real);
            }
            else
            {
                fs.Open(real, FileOpenMode.CreateNew).Dispose();
            }

            node = NewNode(path, real, directory, throughLink: false);
            info = InfoOf(node);
        });
        fileNode = node!;
        fileDesc = null!;
        fileInfo = info;
        normalizedName = null!;
        return status;
    }

    public override int Open(string fileName, uint createOptions, uint grantedAccess, out object fileNode, out object fileDesc,
        out FileInfo fileInfo, out string normalizedName)
    {
        Node? node = null;
        FileInfo info = default;
        string path = ToLinux(fileName);
        int status = Run(() =>
        {
            var resolved = Resolve(path, followLast: true) ?? throw new FsException(FsError.NotFound, fileName);
            if (resolved.Entry.Type is not (FsEntryType.File or FsEntryType.Directory))
            {
                // Device nodes, FIFOs, sockets: visible, but they cannot be opened from Windows.
                throw new FsException(FsError.AccessDenied, fileName);
            }

            node = NewNode(path, resolved.RealPath, resolved.Entry.IsDirectory, resolved.ThroughLink);
            info = InfoOf(resolved.Entry, node.File?.Handle.Length);
        });
        fileNode = node!;
        fileDesc = null!;
        fileInfo = info;
        normalizedName = null!;
        return status;
    }

    public override int Overwrite(object fileNode, object fileDesc, uint fileAttributes, bool replaceFileAttributes, ulong allocationSize,
        out FileInfo fileInfo)
    {
        var node = (Node)fileNode;
        FileInfo info = default;
        int status = Run(() =>
        {
            RequireWritable(node);
            node.File!.Handle.SetLength(0);
            info = InfoOf(node);
        });
        fileInfo = info;
        return status;
    }

    private void RequireWritable(Node node)
    {
        if (fs.IsReadOnly)
        {
            throw new FsException(FsError.ReadOnly, node.Path);
        }

        if (node.ThroughLink || node.File is { Handle.CanWrite: false })
        {
            throw new FsException(FsError.AccessDenied, node.Path);
        }
    }

    public override void Cleanup(object fileNode, object fileDesc, string fileName, uint flags)
    {
        if (fileNode is not Node node || (flags & CleanupDelete) == 0)
        {
            return;
        }

        Run(() =>
        {
            // The node's path is the link itself when a symlink is deleted, never its target.
            var entry = fs.TryStat(node.Path);
            if (entry is null)
            {
                return;
            }

            if (entry.IsDirectory)
            {
                fs.DeleteDirectory(node.Path, recursive: false);
            }
            else
            {
                if (node.File is { } shared)
                {
                    shared.Handle.Dispose();
                    _files.Remove(node.RealPath);
                    foreach (var other in _nodes.Where(n => ReferenceEquals(n.File, shared)).ToList())
                    {
                        other.File = null;
                    }
                }

                fs.DeleteFile(node.Path);
            }
        });
    }

    public override void Close(object fileNode, object fileDesc)
    {
        if (fileNode is Node node)
        {
            Run(() => Release(node));
        }
    }

    // ------------------------------------------------------------------ data

    public override int Read(object fileNode, object fileDesc, IntPtr buffer, ulong offset, uint length, out uint bytesTransferred)
    {
        var node = (Node)fileNode;
        int read = 0;
        byte[] array = ArrayPool<byte>.Shared.Rent((int)length);
        try
        {
            int status = Run(() =>
            {
                var handle = node.File?.Handle ?? throw new FsException(FsError.IsDirectory, node.Path);
                read = offset >= (ulong)handle.Length ? 0 : handle.Read((long)offset, array.AsSpan(0, (int)length));
            });
            if (status == STATUS_SUCCESS && read > 0)
            {
                Marshal.Copy(array, 0, buffer, read);
            }

            bytesTransferred = (uint)read;
            return status == STATUS_SUCCESS && read == 0 ? STATUS_END_OF_FILE : status;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(array);
        }
    }

    public override int Write(object fileNode, object fileDesc, IntPtr buffer, ulong offset, uint length, bool writeToEndOfFile, bool constrainedIo,
        out uint bytesTransferred, out FileInfo fileInfo)
    {
        var node = (Node)fileNode;
        uint written = 0;
        FileInfo info = default;
        byte[] array = ArrayPool<byte>.Shared.Rent((int)Math.Max(1, length));
        try
        {
            Marshal.Copy(buffer, array, 0, (int)length);
            int status = Run(() =>
            {
                RequireWritable(node);
                var handle = node.File?.Handle ?? throw new FsException(FsError.IsDirectory, node.Path);
                long size = handle.Length;
                long position = writeToEndOfFile ? size : (long)offset;
                long count = length;
                if (constrainedIo)
                {
                    // Paging I/O must not extend the file.
                    count = Math.Max(0, Math.Min(count, size - position));
                }

                if (count > 0)
                {
                    handle.Write(position, array.AsSpan(0, (int)count));
                }

                written = (uint)count;
                info = InfoOf(node);
            });
            bytesTransferred = written;
            fileInfo = info;
            return status;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(array);
        }
    }

    public override int Flush(object fileNode, object fileDesc, out FileInfo fileInfo)
    {
        FileInfo info = default;
        int status = Run(() =>
        {
            fs.Flush();
            if (fileNode is Node node)
            {
                info = InfoOf(node);
            }
        });
        fileInfo = info;
        return status;
    }

    public override int GetFileInfo(object fileNode, object fileDesc, out FileInfo fileInfo)
    {
        FileInfo info = default;
        int status = Run(() => info = InfoOf((Node)fileNode));
        fileInfo = info;
        return status;
    }

    public override int SetBasicInfo(object fileNode, object fileDesc, uint fileAttributes, ulong creationTime, ulong lastAccessTime,
        ulong lastWriteTime, ulong changeTime, out FileInfo fileInfo)
    {
        var node = (Node)fileNode;
        FileInfo info = default;
        int status = Run(() =>
        {
            static DateTime? Time(ulong t) => t is 0 or ulong.MaxValue ? null : DateTime.FromFileTimeUtc((long)t);
            if (!fs.IsReadOnly && !node.ThroughLink && (Time(lastWriteTime) is not null || Time(lastAccessTime) is not null))
            {
                fs.SetTimes(node.RealPath, Time(lastAccessTime), Time(lastWriteTime));
            }

            info = InfoOf(node);
        });
        fileInfo = info;
        return status;
    }

    public override int SetFileSize(object fileNode, object fileDesc, ulong newSize, bool setAllocationSize, out FileInfo fileInfo)
    {
        var node = (Node)fileNode;
        FileInfo info = default;
        int status = Run(() =>
        {
            var handle = node.File?.Handle ?? throw new FsException(FsError.IsDirectory, node.Path);
            // The allocation size only matters when it cuts the file.
            if (!setAllocationSize || (ulong)handle.Length > newSize)
            {
                RequireWritable(node);
                handle.SetLength((long)newSize);
            }

            info = InfoOf(node);
        });
        fileInfo = info;
        return status;
    }

    public override int CanDelete(object fileNode, object fileDesc, string fileName)
    {
        var node = (Node)fileNode;
        return Run(() =>
        {
            if (fs.IsReadOnly)
            {
                throw new FsException(FsError.ReadOnly, fileName);
            }

            string parent = FsPath.GetParent(node.Path);
            if (Resolve(parent, followLast: true) is not { ThroughLink: false } p || p.RealPath != parent)
            {
                throw new FsException(FsError.AccessDenied, fileName); // inside a symlinked directory
            }

            var entry = fs.TryStat(node.Path) ?? throw new FsException(FsError.NotFound, fileName);
            if (entry.IsDirectory && fs.List(node.Path).Count > 0)
            {
                throw new FsException(FsError.NotEmpty, fileName);
            }
        });
    }

    public override int Rename(object fileNode, object fileDesc, string fileName, string newFileName, bool replaceIfExists)
    {
        string from = ToLinux(fileName);
        string to = ToLinux(newFileName);
        return Run(() =>
        {
            if (fs.IsReadOnly)
            {
                throw new FsException(FsError.ReadOnly, fileName);
            }

            if (Resolve(FsPath.GetParent(from), followLast: true) is not { ThroughLink: false } a || a.RealPath != FsPath.GetParent(from)
                || Resolve(FsPath.GetParent(to), followLast: true) is not { ThroughLink: false } b || b.RealPath != FsPath.GetParent(to))
            {
                throw new FsException(FsError.AccessDenied, fileName);
            }

            var existing = fs.TryStat(to);
            if (existing is not null && from != to)
            {
                if (!replaceIfExists || existing.IsDirectory)
                {
                    throw new FsException(existing.IsDirectory ? FsError.AccessDenied : FsError.AlreadyExists, newFileName);
                }

                if (_files.ContainsKey(to))
                {
                    throw new FsException(FsError.Busy, newFileName);
                }

                fs.DeleteFile(to);
            }

            fs.Rename(from, to);

            // Open nodes keep their handles (lwext4 handles refer to the inode); only the paths change.
            foreach (var node in _nodes)
            {
                if (FsPath.IsSameOrInside(node.Path, from))
                {
                    node.Path = to + node.Path[from.Length..];
                }

                if (FsPath.IsSameOrInside(node.RealPath, from))
                {
                    string old = node.RealPath;
                    node.RealPath = to + node.RealPath[from.Length..];
                    if (node.File is { } shared && _files.TryGetValue(old, out var s) && ReferenceEquals(s, shared))
                    {
                        _files.Remove(old);
                        _files[node.RealPath] = shared;
                    }
                }
            }
        });
    }

    public override int GetSecurity(object fileNode, object fileDesc, ref byte[] securityDescriptor)
    {
        securityDescriptor = DefaultSecurity;
        return STATUS_SUCCESS;
    }

    public override int SetSecurity(object fileNode, object fileDesc, AccessControlSections sections, byte[] securityDescriptor) =>
        STATUS_SUCCESS; // Linux permissions are edited in ExtDrive itself

    // ------------------------------------------------------------------ directories

    public override int ReadDirectory(object fileNode, object fileDesc, string pattern, string marker, IntPtr buffer, uint length,
        out uint bytesTransferred)
    {
        var node = (Node)fileNode;
        int status = Run(() => fs.List(node.RealPath));
        if (status != STATUS_SUCCESS)
        {
            bytesTransferred = 0;
            return status;
        }

        return SeekableReadDirectory(fileNode, fileDesc, pattern, marker, buffer, length, out bytesTransferred);
    }

    public override bool ReadDirectoryEntry(object fileNode, object fileDesc, string pattern, string marker, ref object context,
        out string fileName, out FileInfo fileInfo)
    {
        var node = (Node)fileNode;
        if (context is not DirectoryContext enumerator)
        {
            var entries = new List<(string, FileInfo)>();
            Run(() =>
            {
                var children = new List<(string, FileInfo)>();
                foreach (var child in fs.List(node.RealPath))
                {
                    if (child.Name.Length == 0 || child.Name.IndexOfAny(['\\', ':', '*', '?', '"', '<', '>', '|']) >= 0)
                    {
                        continue; // not representable on Windows
                    }

                    var info = InfoOf(child);
                    if (child.IsSymlink)
                    {
                        var target = Resolve(FsPath.Combine(node.Path, child.Name), followLast: true);
                        info = target is null ? InfoOf(child with { Type = FsEntryType.File, Size = 0 }) : InfoOf(target.Value.Entry);
                        info.FileAttributes |= target is null ? FileAttributeReadOnly : 0;
                    }

                    children.Add((child.Name, info));
                }

                children.Sort((x, y) => string.CompareOrdinal(x.Item1, y.Item1));
                if (!FsPath.IsRoot(node.Path))
                {
                    var self = InfoOf(node);
                    if (marker is null)
                    {
                        entries.Add((".", self));
                    }

                    if (marker is null || marker == ".")
                    {
                        entries.Add(("..", self));
                    }
                }

                string? after = marker is "." or ".." ? null : marker;
                entries.AddRange(after is null ? children : children.Where(c => string.CompareOrdinal(c.Item1, after) > 0));
            });
            context = enumerator = new DirectoryContext(entries);
        }

        if (enumerator.Index < enumerator.Entries.Count)
        {
            (fileName, fileInfo) = enumerator.Entries[enumerator.Index++];
            return true;
        }

        fileName = null!;
        fileInfo = default;
        return false;
    }

    private sealed class DirectoryContext(List<(string, FileInfo)> entries)
    {
        public List<(string, FileInfo)> Entries { get; } = entries;

        public int Index { get; set; }
    }

    /// <summary>Closes every handle (unmount).</summary>
    public void CloseAll()
    {
        lock (_gate)
        {
            foreach (var shared in _files.Values)
            {
                try
                {
                    shared.Handle.Dispose();
                }
                catch (IOException)
                {
                }
            }

            _files.Clear();
            _nodes.Clear();
        }
    }
}
