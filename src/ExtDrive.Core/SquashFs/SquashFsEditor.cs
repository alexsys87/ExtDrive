using ExtDrive.Core.FileSystems;

namespace ExtDrive.Core.SquashFs;

/// <summary>
/// Writable view of a read-only SquashFS image. Changes are kept on the PC (new and changed file contents in a
/// temporary folder, everything else in memory) until <see cref="BuildTree"/> turns the result into a tree for
/// <see cref="SquashFsWriter"/>. Nothing is written to the image itself.
/// </summary>
public sealed class SquashFsEditor : IFileSystem
{
    private readonly object _gate = new();
    private readonly Dictionary<ulong, Ino> _lowerLinks = [];
    private readonly string _stageDir;
    private readonly Node _root;
    private ulong _nextInode;
    private long _stagedBytes;
    private bool _disposed;

    /// <param name="lower">The image being edited; it must stay open while the editor is used.</param>
    /// <param name="capacity">How large the rebuilt image may become (shown as the volume size).</param>
    /// <param name="stagingDirectory">Parent folder for the staged contents; the system temp folder by default.</param>
    public SquashFsEditor(SquashFsFileSystem lower, long capacity, string? stagingDirectory = null)
    {
        Lower = lower;
        Capacity = capacity;
        _stageDir = Path.Combine(stagingDirectory ?? Path.GetTempPath(), "ExtDrive-squashfs-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_stageDir);
        _nextInode = Math.Max(lower.InodeCount, 1) + 1UL;
        var rootEntry = lower.Stat("/");
        _root = new Node(string.Empty, FromLower(rootEntry)) { LowerDir = "/" };
    }

    /// <summary>Raised (outside the lock) after every change.</summary>
    public event EventHandler? Changed;

    public SquashFsFileSystem Lower { get; }

    /// <summary>Size limit of the rebuilt image (bytes).</summary>
    public long Capacity { get; set; }

    /// <summary>Number of changes made so far; 0 means the content equals the image.</summary>
    public int ChangeCount { get; private set; }

    public bool IsModified => ChangeCount > 0;

    /// <summary>Owner given to new files and directories.</summary>
    public uint DefaultUid { get; set; }

    public uint DefaultGid { get; set; }

    public uint NewFileMode { get; set; } = Convert.ToUInt32("644", 8);

    public uint NewDirectoryMode { get; set; } = Convert.ToUInt32("755", 8);

    public FsKind Kind => FsKind.SquashFs;

    public string Label => Lower.Label;

    public bool IsReadOnly => false;

    public long TotalBytes => Capacity;

    /// <summary>Rough estimate: the old image plus everything staged, uncompressed.</summary>
    public long FreeBytes
    {
        get
        {
            lock (_gate)
            {
                return Math.Max(0, Capacity - Lower.BytesUsed - _stagedBytes);
            }
        }
    }

    public int BlockSize => Lower.BlockSize;

    // ------------------------------------------------------------------ model

    private sealed class Ino
    {
        public FsEntryType Type;
        public uint Mode;
        public uint Uid;
        public uint Gid;
        public DateTime MTime;
        public long Size;
        public uint Device;
        public string? Target;
        public ulong Number;

        /// <summary>Path of the content (and xattrs) in the lower image; null for new inodes.</summary>
        public string? LowerPath;

        /// <summary>Staged content on the PC; overrides <see cref="LowerPath"/>'s content.</summary>
        public string? Staged;

        public int OpenWriters;

        /// <summary>Hard-linked in the lower image.</summary>
        public bool Shared;
    }

    private sealed class Node(string name, Ino ino)
    {
        public string Name = name;
        public Node? Parent;
        public readonly Ino Ino = ino;

        /// <summary>Directory of the lower image whose entries this directory started with.</summary>
        public string? LowerDir;

        /// <summary>Children by name; null until loaded from <see cref="LowerDir"/>.</summary>
        public Dictionary<string, Node>? Children;

        public string Path => Parent is null ? FsPath.Root : FsPath.Combine(Parent.Path, Name);
    }

    private Ino FromLower(FsEntry e)
    {
        if (e.Type != FsEntryType.Directory && e.Links > 1 && _lowerLinks.TryGetValue(e.Inode, out var shared))
        {
            return shared;
        }

        var ino = new Ino
        {
            Type = e.Type,
            Mode = e.Mode,
            Uid = e.Uid,
            Gid = e.Gid,
            MTime = e.ModifiedUtc,
            Size = e.Size,
            Device = e.Device,
            Number = e.Inode,
            LowerPath = e.Path,
            Target = e.Type == FsEntryType.Symlink ? Lower.ReadLink(e.Path) : null,
        };
        if (e.Type != FsEntryType.Directory && e.Links > 1)
        {
            ino.Shared = true;
            _lowerLinks[e.Inode] = ino;
        }

        return ino;
    }

    private Dictionary<string, Node> Children(Node dir)
    {
        if (dir.Children is null)
        {
            var children = new Dictionary<string, Node>(StringComparer.Ordinal);
            if (dir.LowerDir is not null)
            {
                foreach (var e in Lower.List(dir.LowerDir))
                {
                    var child = new Node(e.Name, FromLower(e)) { Parent = dir };
                    if (e.Type == FsEntryType.Directory)
                    {
                        child.LowerDir = e.Path;
                    }

                    children[e.Name] = child;
                }
            }

            dir.Children = children;
        }

        return dir.Children;
    }

    private Node? Find(string path)
    {
        var node = _root;
        foreach (var part in FsPath.Normalize(path).Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (node.Ino.Type != FsEntryType.Directory || !Children(node).TryGetValue(part, out var next))
            {
                return null;
            }

            node = next;
        }

        return node;
    }

    private Node Get(string path) => Find(path) ?? throw new FsException(FsError.NotFound, $"{path}: not found");

    /// <summary>Parent directory of a new entry, and its name; fails if it already exists.</summary>
    private (Node Parent, string Name) PrepareNew(string path)
    {
        path = FsPath.Normalize(path);
        if (path == FsPath.Root)
        {
            throw new FsException(FsError.AlreadyExists, "/: already exists");
        }

        string name = FsPath.GetName(path);
        if (!FsPath.IsValidName(name))
        {
            throw new FsException(FsError.InvalidName, $"{path}: invalid name");
        }

        var parent = Get(FsPath.GetParent(path));
        if (parent.Ino.Type != FsEntryType.Directory)
        {
            throw new FsException(FsError.NotDirectory, $"{FsPath.GetParent(path)}: not a directory");
        }

        if (Children(parent).ContainsKey(name))
        {
            throw new FsException(FsError.AlreadyExists, $"{path}: already exists");
        }

        return (parent, name);
    }

    private Ino NewIno(FsEntryType type, uint mode) => new()
    {
        Type = type,
        Mode = mode,
        Uid = DefaultUid,
        Gid = DefaultGid,
        MTime = DateTime.UtcNow,
        Number = _nextInode++,
    };

    private static void Touch(Node dir) => dir.Ino.MTime = DateTime.UtcNow;

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);

    private void Mutate(Action action)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            action();
            ChangeCount++;
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    private FsEntry ToEntry(Node node)
    {
        var ino = node.Ino;
        int links = 1;
        if (ino.Type == FsEntryType.Directory)
        {
            links = 2 + (node.Children?.Values.Count(c => c.Ino.Type == FsEntryType.Directory) ?? 0);
        }

        return new FsEntry
        {
            Name = node.Name,
            Path = node.Path,
            Type = ino.Type,
            Size = ino.Type == FsEntryType.Directory ? 0 : ino.Size,
            Mode = ino.Mode & 0xFFF,
            Uid = ino.Uid,
            Gid = ino.Gid,
            ModifiedUtc = ino.MTime,
            AccessedUtc = ino.MTime,
            ChangedUtc = ino.MTime,
            Inode = ino.Number,
            Links = (uint)links,
            Device = ino.Device,
        };
    }

    // ------------------------------------------------------------------ IFileSystem: reading

    public FsEntry Stat(string path) => TryStat(path) ?? throw new FsException(FsError.NotFound, $"{path}: not found");

    public FsEntry? TryStat(string path)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            var node = Find(path);
            return node is null ? null : ToEntry(node);
        }
    }

    public IReadOnlyList<FsEntry> List(string path)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            var node = Get(path);
            if (node.Ino.Type != FsEntryType.Directory)
            {
                throw new FsException(FsError.NotDirectory, $"{path}: not a directory");
            }

            return Children(node).Values.OrderBy(n => n.Name, StringComparer.Ordinal).Select(ToEntry).ToList();
        }
    }

    public string ReadLink(string path)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            var node = Get(path);
            return node.Ino.Type == FsEntryType.Symlink ? node.Ino.Target ?? string.Empty : throw new FsException(FsError.InvalidName, $"{path}: not a symbolic link");
        }
    }

    public IFileHandle Open(string path, FileOpenMode mode)
    {
        bool changed = false;
        IFileHandle handle;
        lock (_gate)
        {
            ThrowIfDisposed();
            path = FsPath.Normalize(path);
            var node = Find(path);
            if (node is null)
            {
                if (mode is FileOpenMode.Read or FileOpenMode.ReadWrite)
                {
                    throw new FsException(FsError.NotFound, $"{path}: not found");
                }

                var (parent, name) = PrepareNew(path);
                node = new Node(name, NewIno(FsEntryType.File, NewFileMode)) { Parent = parent };
                node.Ino.Staged = NewStageFile();
                Children(parent)[name] = node;
                Touch(parent);
                changed = true;
            }
            else if (mode == FileOpenMode.CreateNew)
            {
                throw new FsException(FsError.AlreadyExists, $"{path}: already exists");
            }

            var ino = node.Ino;
            if (ino.Type == FsEntryType.Directory)
            {
                throw new FsException(FsError.IsDirectory, $"{path}: is a directory");
            }

            if (ino.Type != FsEntryType.File)
            {
                throw new FsException(FsError.NotSupported, $"{path}: not a regular file");
            }

            if (mode == FileOpenMode.Read)
            {
                handle = ino.Staged is not null
                    ? new StagedHandle(this, path, ino, writable: false)
                    : Lower.Open(ino.LowerPath!, FileOpenMode.Read);
            }
            else
            {
                if (ino.Staged is null)
                {
                    StageCopy(ino);
                }

                if (mode == FileOpenMode.CreateOrTruncate && ino.Size != 0)
                {
                    using (var f = new FileStream(ino.Staged!, FileMode.Open, FileAccess.Write, FileShare.ReadWrite))
                    {
                        f.SetLength(0);
                    }

                    _stagedBytes -= ino.Size;
                    ino.Size = 0;
                    ino.MTime = DateTime.UtcNow;
                    changed = true;
                }

                handle = new StagedHandle(this, path, ino, writable: true);
            }

            if (changed)
            {
                ChangeCount++;
            }
        }

        if (changed)
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }

        return handle;
    }

    private string NewStageFile()
    {
        var file = Path.Combine(_stageDir, Guid.NewGuid().ToString("N"));
        File.Create(file).Dispose();
        return file;
    }

    /// <summary>Copies a file of the lower image to the staging folder (copy on write).</summary>
    private void StageCopy(Ino ino)
    {
        var file = NewStageFile();
        try
        {
            using var src = Lower.Open(ino.LowerPath!, FileOpenMode.Read);
            using var dst = new FileStream(file, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
            var buffer = new byte[1 << 20];
            long offset = 0;
            int n;
            while ((n = src.Read(offset, buffer)) > 0)
            {
                dst.Write(buffer, 0, n);
                offset += n;
            }
        }
        catch
        {
            File.Delete(file);
            throw;
        }

        ino.Staged = file;
        _stagedBytes += ino.Size;
    }

    // ------------------------------------------------------------------ IFileSystem: changes

    public void CreateDirectory(string path) => Mutate(() =>
    {
        var (parent, name) = PrepareNew(path);
        var node = new Node(name, NewIno(FsEntryType.Directory, NewDirectoryMode)) { Parent = parent, Children = new(StringComparer.Ordinal) };
        Children(parent)[name] = node;
        Touch(parent);
    });

    public void CreateSymlink(string path, string target) => Mutate(() =>
    {
        if (string.IsNullOrEmpty(target))
        {
            throw new FsException(FsError.InvalidName, $"{path}: empty symbolic link target");
        }

        var (parent, name) = PrepareNew(path);
        var ino = NewIno(FsEntryType.Symlink, Convert.ToUInt32("777", 8));
        ino.Target = target;
        ino.Size = System.Text.Encoding.UTF8.GetByteCount(target);
        Children(parent)[name] = new Node(name, ino) { Parent = parent };
        Touch(parent);
    });

    public void DeleteFile(string path) => Mutate(() =>
    {
        var node = Get(path);
        if (node.Ino.Type == FsEntryType.Directory)
        {
            throw new FsException(FsError.IsDirectory, $"{path}: is a directory");
        }

        Remove(node);
    });

    public void DeleteDirectory(string path, bool recursive) => Mutate(() =>
    {
        var node = Get(path);
        if (node.Parent is null)
        {
            throw new FsException(FsError.Busy, "The root directory cannot be deleted.");
        }

        if (node.Ino.Type != FsEntryType.Directory)
        {
            throw new FsException(FsError.NotDirectory, $"{path}: not a directory");
        }

        if (!recursive && Children(node).Count > 0)
        {
            throw new FsException(FsError.NotEmpty, $"{path}: directory is not empty");
        }

        Remove(node);
    });

    private void Remove(Node node)
    {
        var parent = node.Parent!;
        Children(parent).Remove(node.Name);
        node.Parent = null;
        Touch(parent);
        ReleaseStaged(node);
    }

    /// <summary>Drops staged contents of a removed subtree (hard-linked inodes may be reachable elsewhere, so they keep theirs).</summary>
    private void ReleaseStaged(Node removed)
    {
        var inos = new List<Ino>();
        Collect(removed, inos);
        foreach (var ino in inos)
        {
            if (ino.Shared || ino.OpenWriters > 0)
            {
                continue;
            }

            try
            {
                File.Delete(ino.Staged!);
            }
            catch (IOException)
            {
            }

            _stagedBytes -= ino.Size;
            ino.Staged = null;
        }

        static void Collect(Node n, List<Ino> list)
        {
            if (n.Ino.Staged is not null)
            {
                list.Add(n.Ino);
            }

            if (n.Children is not null)
            {
                foreach (var c in n.Children.Values)
                {
                    Collect(c, list);
                }
            }
        }
    }

    public void Rename(string source, string destination) => Mutate(() =>
    {
        source = FsPath.Normalize(source);
        destination = FsPath.Normalize(destination);
        var node = Get(source);
        if (node.Parent is null)
        {
            throw new FsException(FsError.Busy, "The root directory cannot be renamed.");
        }

        if (node.Ino.Type == FsEntryType.Directory && FsPath.IsSameOrInside(destination, source))
        {
            throw new FsException(FsError.InvalidName, $"{source}: cannot move a directory into itself");
        }

        var (parent, name) = PrepareNew(destination);
        var oldParent = node.Parent;
        Children(oldParent).Remove(node.Name);
        node.Name = name;
        node.Parent = parent;
        Children(parent)[name] = node;
        Touch(oldParent);
        Touch(parent);
    });

    public void SetMode(string path, uint mode) => Mutate(() => Get(path).Ino.Mode = mode & 0xFFF);

    public void SetOwner(string path, uint uid, uint gid) => Mutate(() =>
    {
        var ino = Get(path).Ino;
        ino.Uid = uid;
        ino.Gid = gid;
    });

    public void SetTimes(string path, DateTime? accessedUtc, DateTime? modifiedUtc)
    {
        if (modifiedUtc is null)
        {
            return; // SquashFS keeps only the modification time
        }

        Mutate(() => Get(path).Ino.MTime = modifiedUtc.Value);
    }

    public void Flush()
    {
    }

    /// <summary>Forgets every change.</summary>
    public void Discard()
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            if (_root.Children is not null)
            {
                foreach (var c in _root.Children.Values.ToList())
                {
                    ReleaseStaged(c);
                }
            }

            _root.Children = null;
            _lowerLinks.Clear();
            var rootEntry = Lower.Stat("/");
            _root.Ino.Mode = rootEntry.Mode;
            _root.Ino.Uid = rootEntry.Uid;
            _root.Ino.Gid = rootEntry.Gid;
            _root.Ino.MTime = rootEntry.ModifiedUtc;
            _stagedBytes = 0;
            ChangeCount = 0;
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    // ------------------------------------------------------------------ building

    /// <summary>
    /// The edited content as a tree for <see cref="SquashFsWriter"/>. Unchanged files are read from the lower image,
    /// changed and new ones from the staging folder; extended attributes of existing inodes are kept.
    /// </summary>
    public SquashTreeNode BuildTree(CancellationToken ct = default)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            var map = new Dictionary<Ino, SquashTreeInode>(ReferenceEqualityComparer.Instance);
            var tree = new SquashTreeNode(string.Empty, ToTreeInode(_root.Ino, map));
            var stack = new Stack<(Node Source, SquashTreeNode Target)>();
            stack.Push((_root, tree));
            while (stack.Count > 0)
            {
                ct.ThrowIfCancellationRequested();
                var (source, target) = stack.Pop();
                foreach (var child in Children(source).Values)
                {
                    if (child.Ino.OpenWriters > 0)
                    {
                        throw new FsException(FsError.Busy, $"{child.Path}: the file is still open for writing.");
                    }

                    var node = target.Add(new SquashTreeNode(child.Name, ToTreeInode(child.Ino, map)));
                    if (child.Ino.Type == FsEntryType.Directory)
                    {
                        stack.Push((child, node));
                    }
                }
            }

            return tree;
        }
    }

    private SquashTreeInode ToTreeInode(Ino ino, Dictionary<Ino, SquashTreeInode> map)
    {
        if (map.TryGetValue(ino, out var done))
        {
            return done;
        }

        Func<Stream>? open = null;
        long size = ino.Type == FsEntryType.File ? ino.Size : 0;
        if (ino.Type == FsEntryType.File)
        {
            if (ino.Staged is not null)
            {
                string file = ino.Staged;
                size = new FileInfo(file).Length;
                open = () => new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1 << 16);
            }
            else
            {
                string lowerPath = ino.LowerPath!;
                open = () => new FileHandleStream(Lower.Open(lowerPath, FileOpenMode.Read));
            }
        }

        var result = new SquashTreeInode
        {
            Type = ino.Type,
            Mode = ino.Mode & 0xFFF,
            Uid = ino.Uid,
            Gid = ino.Gid,
            MTime = new DateTimeOffset(DateTime.SpecifyKind(ino.MTime, DateTimeKind.Utc)).ToUnixTimeSeconds(),
            Size = size,
            OpenData = open,
            LinkTarget = ino.Target,
            Device = ino.Device,
            Xattrs = ino.LowerPath is not null && Lower.Settings.StoreXattrs ? Lower.ReadXattrs(ino.LowerPath) : null,
        };
        map[ino] = result;
        return result;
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
        }

        try
        {
            Directory.Delete(_stageDir, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    // ------------------------------------------------------------------ handles

    private sealed class StagedHandle : IFileHandle
    {
        private readonly SquashFsEditor _owner;
        private readonly Ino _ino;
        private readonly FileStream _stream;
        private bool _disposed;

        public StagedHandle(SquashFsEditor owner, string path, Ino ino, bool writable)
        {
            _owner = owner;
            _ino = ino;
            Path = path;
            CanWrite = writable;
            _stream = new FileStream(ino.Staged!, FileMode.Open, writable ? FileAccess.ReadWrite : FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (writable)
            {
                ino.OpenWriters++;
            }
        }

        public string Path { get; }

        public long Length
        {
            get
            {
                lock (_owner._gate)
                {
                    return _ino.Size;
                }
            }
        }

        public bool CanWrite { get; }

        public int Read(long offset, Span<byte> buffer)
        {
            lock (_owner._gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                long left = _ino.Size - offset;
                if (left <= 0)
                {
                    return 0;
                }

                if (buffer.Length > left)
                {
                    buffer = buffer[..(int)left];
                }

                return RandomAccess.Read(_stream.SafeFileHandle, buffer, offset);
            }
        }

        public void Write(long offset, ReadOnlySpan<byte> data)
        {
            if (!CanWrite)
            {
                throw new FsException(FsError.AccessDenied, $"{Path}: opened read-only");
            }

            lock (_owner._gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                RandomAccess.Write(_stream.SafeFileHandle, data, offset);
                long end = offset + data.Length;
                if (end > _ino.Size)
                {
                    _owner._stagedBytes += end - _ino.Size;
                    _ino.Size = end;
                }

                _ino.MTime = DateTime.UtcNow;
                _owner.ChangeCount++;
            }

            _owner.Changed?.Invoke(_owner, EventArgs.Empty);
        }

        public void SetLength(long length)
        {
            if (!CanWrite)
            {
                throw new FsException(FsError.AccessDenied, $"{Path}: opened read-only");
            }

            ArgumentOutOfRangeException.ThrowIfNegative(length);
            lock (_owner._gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                RandomAccess.SetLength(_stream.SafeFileHandle, length);
                _owner._stagedBytes += length - _ino.Size;
                _ino.Size = length;
                _ino.MTime = DateTime.UtcNow;
                _owner.ChangeCount++;
            }

            _owner.Changed?.Invoke(_owner, EventArgs.Empty);
        }

        public void Dispose()
        {
            lock (_owner._gate)
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                if (CanWrite)
                {
                    _ino.OpenWriters--;
                }

                _stream.Dispose();
            }
        }
    }
}

/// <summary>Read-only sequential stream over an <see cref="IFileHandle"/>; disposes the handle.</summary>
internal sealed class FileHandleStream(IFileHandle handle) : Stream
{
    private long _position;

    public override bool CanRead => true;

    public override bool CanSeek => true;

    public override bool CanWrite => false;

    public override long Length => handle.Length;

    public override long Position
    {
        get => _position;
        set => _position = value;
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        int n = handle.Read(_position, buffer);
        _position += n;
        return n;
    }

    public override long Seek(long offset, SeekOrigin origin) => _position = origin switch
    {
        SeekOrigin.Begin => offset,
        SeekOrigin.Current => _position + offset,
        _ => Length + offset,
    };

    public override void Flush()
    {
    }

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            handle.Dispose();
        }

        base.Dispose(disposing);
    }
}
