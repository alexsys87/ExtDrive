using System.Runtime.InteropServices;
using System.Text;
using ExtDrive.Core.FileSystems;
using ExtDrive.Core.IO;
using static ExtDrive.Core.Ext.ExtNative;

namespace ExtDrive.Core.Ext;

/// <summary>How an ext2/3/4 file system is opened.</summary>
public sealed record ExtOpenOptions
{
    /// <summary>Never write to the device.</summary>
    public bool ReadOnly { get; init; }

    /// <summary>
    /// Replay the journal when the file system was not unmounted cleanly (needs_recovery). Without it a writable
    /// open fails, because writing on top of an unreplayed journal damages the file system.
    /// </summary>
    public bool ReplayJournal { get; init; } = true;

    /// <summary>Owner of new files and directories.</summary>
    public uint DefaultUid { get; init; }

    public uint DefaultGid { get; init; }

    /// <summary>Permissions of new files (0644).</summary>
    public uint FileMode { get; init; } = Convert.ToUInt32("644", 8);

    /// <summary>Permissions of new directories (0755).</summary>
    public uint DirectoryMode { get; init; } = Convert.ToUInt32("755", 8);

    /// <summary>Dispose the device together with the file system.</summary>
    public bool OwnsDevice { get; init; }
}

/// <summary>ext2/ext3/ext4 through lwext4 (read and write, journal replay and journaled writes).</summary>
public sealed class ExtFileSystem : IFileSystem
{
    private readonly IBlockDevice _device;
    private readonly ExtOpenOptions _options;
    private readonly DeviceContext _context;
    private GCHandle _contextHandle;
    private IntPtr _volume;
    private readonly HashSet<ExtFileHandle> _handles = [];

    private ExtFileSystem(IBlockDevice device, ExtOpenOptions options, ExtSuperblock superblock)
    {
        _device = device;
        _options = options;
        _context = new DeviceContext(device);
        Superblock = superblock;
        Kind = superblock.Kind;
        Label = superblock.VolumeName;
    }

    public FsKind Kind { get; }

    public string Label { get; }

    public bool IsReadOnly { get; private set; }

    /// <summary>The superblock as it was before opening.</summary>
    public ExtSuperblock Superblock { get; }

    /// <summary>The journal was replayed while opening (the card had been removed unsafely).</summary>
    public bool JournalReplayed { get; private set; }

    /// <summary>Opened read-only while the journal still needs replaying: recent changes may be missing.</summary>
    public bool JournalPending { get; private set; }

    /// <summary>Changes are written through the jbd2 journal.</summary>
    public bool JournalActive { get; private set; }

    public int BlockSize { get; private set; }

    public long TotalBytes { get; private set; }

    public long FreeBytes
    {
        get
        {
            lock (Gate)
            {
                ThrowIfClosed();
                return xd_info(_volume, out var info) == 0 ? (long)(info.FreeBlocks * info.BlockSize) : 0;
            }
        }
    }

    /// <summary>True if the native library can be loaded (extdrive_native next to the program).</summary>
    public static bool IsNativeAvailable(out string? error)
    {
        try
        {
            int abi = xd_abi_version();
            error = abi == AbiVersion ? null : $"extdrive_native ABI {abi}, expected {AbiVersion}";
            return error is null;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            error = ex.Message;
            return false;
        }
    }

    public static ExtFileSystem Open(IBlockDevice device, ExtOpenOptions? options = null)
    {
        options ??= new ExtOpenOptions();
        var head = device.ReadBytesClamped(0, 2048);
        var sb = ExtSuperblock.Parse(head.AsSpan(1024, 1024))
            ?? throw new FsException(FsError.Corrupt, "No ext2/ext3/ext4 superblock found.");
        if (!sb.NativeCanOpen)
        {
            var features = sb.CanOpen ? sb.ManagedReadFeatures : sb.UnsupportedFeatures;
            throw new FsException(FsError.NotSupported,
                "The file system uses features lwext4 does not support: " + string.Join(", ", features)
                + (sb.CanOpen ? " (ExtReader opens it read-only)." : "."));
        }

        bool readOnly = options.ReadOnly || !device.CanWrite || !sb.CanWrite;
        if (!readOnly && sb.NeedsRecovery && !options.ReplayJournal)
        {
            throw new FsException(FsError.Busy,
                "The journal needs to be replayed before writing (the device was not removed safely).");
        }

        var fs = new ExtFileSystem(device, options, sb);
        try
        {
            fs.Mount(readOnly);
            return fs;
        }
        catch
        {
            fs.Dispose();
            throw;
        }
    }

    private void Mount(bool readOnly)
    {
        _contextHandle = GCHandle.Alloc(_context);
        lock (Gate)
        {
            long size = _device.Length / _device.SectorSize * _device.SectorSize;
            int r = xd_mount((ulong)size, (uint)_device.SectorSize, ReadCallbackPointer, WriteCallbackPointer, FlushCallbackPointer,
                GCHandle.ToIntPtr(_contextHandle), readOnly ? 1 : 0, out _volume);
            Check(r, "mount", "/");

            if (xd_needs_recovery(_volume) != 0)
            {
                if (readOnly)
                {
                    JournalPending = true;
                }
                else
                {
                    Check(xd_recover(_volume), "journal replay", "/");
                    JournalReplayed = true;
                }
            }

            Check(xd_info(_volume, out var info), "statfs", "/");
            IsReadOnly = info.ReadOnly != 0;
            if (!IsReadOnly)
            {
                Check(xd_journal_start(_volume), "journal start", "/");
                Check(xd_info(_volume, out info), "statfs", "/");
            }

            JournalActive = info.JournalActive != 0;
            BlockSize = (int)info.BlockSize;
            TotalBytes = (long)(info.BlocksCount * info.BlockSize);
        }
    }

    private void Check(int errno, string operation, string path)
    {
        if (errno == 0)
        {
            return;
        }

        var error = _context.LastError;
        _context.LastError = null;
        if (error is not null)
        {
            throw new FsException(FsError.Io, $"{operation} {path}: {error.Message}", error);
        }

        throw FsException.FromErrno(errno, operation, path);
    }

    private void ThrowIfClosed() => ObjectDisposedException.ThrowIf(_volume == IntPtr.Zero, this);

    private void ThrowIfReadOnly()
    {
        if (IsReadOnly)
        {
            throw new FsException(FsError.ReadOnly, "The file system is opened read-only.");
        }
    }

    private static DateTime FromUnix(long seconds) => seconds <= 0 ? DateTime.UnixEpoch : DateTime.UnixEpoch.AddSeconds(seconds);

    private static long Now() => DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    private static FsEntry ToEntry(string path, in XdStat st) => new()
    {
        Name = path == FsPath.Root ? string.Empty : FsPath.GetName(path),
        Path = path,
        Type = FsMode.TypeOf((uint)st.Mode),
        Size = (long)st.Size,
        Mode = (uint)st.Mode & 0xFFF,
        Uid = (uint)st.Uid,
        Gid = (uint)st.Gid,
        ModifiedUtc = FromUnix(st.Mtime),
        AccessedUtc = FromUnix(st.Atime),
        ChangedUtc = FromUnix(st.Ctime),
        Inode = st.Ino,
        Links = (uint)st.Links,
        Device = (uint)st.Dev,
    };

    public FsEntry Stat(string path) => TryStat(path) ?? throw new FsException(FsError.NotFound, $"{path}: not found");

    public FsEntry? TryStat(string path)
    {
        path = FsPath.Normalize(path);
        lock (Gate)
        {
            ThrowIfClosed();
            int r = xd_stat_path(_volume, path, out var st);
            if (r == 0)
            {
                return ToEntry(path, st);
            }

            if (FsException.FromErrno(r) == FsError.NotFound || FsException.FromErrno(r) == FsError.NotDirectory)
            {
                return null;
            }

            Check(r, "stat", path);
            return null;
        }
    }

    public unsafe IReadOnlyList<FsEntry> List(string path)
    {
        path = FsPath.Normalize(path);
        var names = new List<(string Name, uint Type)>();
        lock (Gate)
        {
            ThrowIfClosed();
            Check(xd_stat_path(_volume, path, out var self), "stat", path);
            if (FsMode.TypeOf((uint)self.Mode) != FsEntryType.Directory)
            {
                throw new FsException(FsError.NotDirectory, $"{path}: not a directory");
            }

            Check(xd_dir_open(_volume, path, out var dir), "opendir", path);
            try
            {
                byte* name = stackalloc byte[512];
                while (true)
                {
                    int r = xd_dir_next(dir, name, 512, out _, out uint type);
                    if (r < 0)
                    {
                        Check(-r, "readdir", path);
                    }

                    if (r <= 0)
                    {
                        break;
                    }

                    string text = Marshal.PtrToStringUTF8((IntPtr)name) ?? string.Empty;
                    if (text is "." or ".." || text.Length == 0)
                    {
                        continue;
                    }

                    names.Add((text, type));
                }
            }
            finally
            {
                xd_dir_close(dir);
            }

            var result = new List<FsEntry>(names.Count);
            foreach (var (name, type) in names)
            {
                string child = FsPath.Combine(path, name);
                if (xd_stat_path(_volume, child, out var st) == 0)
                {
                    result.Add(ToEntry(child, st));
                }
                else
                {
                    _context.LastError = null;
                    result.Add(new FsEntry { Name = name, Path = child, Type = DirentType(type) });
                }
            }

            return result;
        }
    }

    private static FsEntryType DirentType(uint type) => type switch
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

    public IFileHandle Open(string path, FileOpenMode mode)
    {
        path = FsPath.Normalize(path);
        if (path == FsPath.Root)
        {
            throw new FsException(FsError.IsDirectory, "/: is a directory");
        }

        bool write = mode != FileOpenMode.Read;
        int flags = mode switch
        {
            FileOpenMode.Read => ORdOnly,
            FileOpenMode.ReadWrite => ORdWr,
            FileOpenMode.CreateNew => ORdWr | OCreat | OExcl,
            FileOpenMode.CreateOrTruncate => ORdWr | OCreat | OTrunc,
            _ => ORdWr | OCreat,
        };

        lock (Gate)
        {
            ThrowIfClosed();
            if (write)
            {
                ThrowIfReadOnly();
            }

            bool existed = xd_stat_path(_volume, path, out var st) == 0;
            if (existed)
            {
                var type = FsMode.TypeOf((uint)st.Mode);
                if (type == FsEntryType.Directory)
                {
                    throw new FsException(FsError.IsDirectory, $"{path}: is a directory");
                }

                if (type != FsEntryType.File)
                {
                    throw new FsException(FsError.NotSupported, $"{path}: not a regular file");
                }

                if (mode == FileOpenMode.CreateNew)
                {
                    throw new FsException(FsError.AlreadyExists, $"{path}: already exists");
                }
            }
            else
            {
                _context.LastError = null;
                if (mode is FileOpenMode.Read or FileOpenMode.ReadWrite)
                {
                    throw new FsException(FsError.NotFound, $"{path}: not found");
                }

                RequireParentDirectory(path);
            }

            Check(xd_open(_volume, path, flags, out var file), "open", path);
            if (!existed)
            {
                InitializeNew(path, _options.FileMode);
            }
            else if (mode == FileOpenMode.CreateOrTruncate)
            {
                _ = xd_set_times(_volume, path, -1, Now(), Now());
            }

            var handle = new ExtFileHandle(this, path, file, write);
            _handles.Add(handle);
            return handle;
        }
    }

    /// <summary>Permissions, owner and times of a just created inode, and the parent's mtime (caller holds Gate).</summary>
    private void InitializeNew(string path, uint mode)
    {
        long now = Now();
        _ = xd_chmod(_volume, path, mode);
        if (_options.DefaultUid != 0 || _options.DefaultGid != 0)
        {
            _ = xd_chown(_volume, path, _options.DefaultUid, _options.DefaultGid);
        }

        _ = xd_set_times(_volume, path, now, now, now);
        TouchParent(path);
    }

    private void TouchParent(string path)
    {
        long now = Now();
        _ = xd_set_times(_volume, FsPath.GetParent(path), -1, now, now);
    }

    private void RequireParentDirectory(string path)
    {
        string parent = FsPath.GetParent(path);
        if (xd_stat_path(_volume, parent, out var st) != 0)
        {
            _context.LastError = null;
            throw new FsException(FsError.NotFound, $"{parent}: not found");
        }

        if (FsMode.TypeOf((uint)st.Mode) != FsEntryType.Directory)
        {
            throw new FsException(FsError.NotDirectory, $"{parent}: not a directory");
        }

        if (!FsPath.IsValidName(FsPath.GetName(path)))
        {
            throw new FsException(FsError.InvalidName, $"{path}: invalid name");
        }
    }

    public void CreateDirectory(string path)
    {
        path = FsPath.Normalize(path);
        lock (Gate)
        {
            ThrowIfClosed();
            ThrowIfReadOnly();
            if (xd_lstat_exists(_volume, path) != 0)
            {
                throw new FsException(FsError.AlreadyExists, $"{path}: already exists");
            }

            RequireParentDirectory(path);
            Check(xd_mkdir(_volume, path), "mkdir", path);
            InitializeNew(path, _options.DirectoryMode);
        }
    }

    public void DeleteFile(string path)
    {
        path = FsPath.Normalize(path);
        lock (Gate)
        {
            ThrowIfClosed();
            ThrowIfReadOnly();
            Check(xd_stat_path(_volume, path, out var st), "stat", path);
            if (FsMode.TypeOf((uint)st.Mode) == FsEntryType.Directory)
            {
                throw new FsException(FsError.IsDirectory, $"{path}: is a directory");
            }

            Check(xd_unlink(_volume, path), "unlink", path);
            TouchParent(path);
        }
    }

    public void DeleteDirectory(string path, bool recursive)
    {
        path = FsPath.Normalize(path);
        if (path == FsPath.Root)
        {
            throw new FsException(FsError.InvalidName, "The root directory cannot be removed.");
        }

        lock (Gate)
        {
            ThrowIfClosed();
            ThrowIfReadOnly();
            Check(xd_stat_path(_volume, path, out var st), "stat", path);
            if (FsMode.TypeOf((uint)st.Mode) != FsEntryType.Directory)
            {
                throw new FsException(FsError.NotDirectory, $"{path}: not a directory");
            }

            if (!recursive && HasChildren(path))
            {
                throw new FsException(FsError.NotEmpty, $"{path}: directory is not empty");
            }

            Check(xd_rmdir_recursive(_volume, path), "rmdir", path);
            TouchParent(path);
        }
    }

    private unsafe bool HasChildren(string path)
    {
        Check(xd_dir_open(_volume, path, out var dir), "opendir", path);
        try
        {
            byte* name = stackalloc byte[512];
            while (xd_dir_next(dir, name, 512, out _, out _) > 0)
            {
                string text = Marshal.PtrToStringUTF8((IntPtr)name) ?? string.Empty;
                if (text is not ("." or ".." or ""))
                {
                    return true;
                }
            }

            return false;
        }
        finally
        {
            xd_dir_close(dir);
        }
    }

    public void Rename(string source, string destination)
    {
        source = FsPath.Normalize(source);
        destination = FsPath.Normalize(destination);
        if (source == FsPath.Root || destination == FsPath.Root)
        {
            throw new FsException(FsError.InvalidName, "The root directory cannot be renamed.");
        }

        if (source == destination)
        {
            return;
        }

        lock (Gate)
        {
            ThrowIfClosed();
            ThrowIfReadOnly();
            Check(xd_stat_path(_volume, source, out var st), "stat", source);
            if (FsMode.TypeOf((uint)st.Mode) == FsEntryType.Directory && FsPath.IsSameOrInside(destination, source))
            {
                throw new FsException(FsError.InvalidName, $"{source} cannot be moved into itself.");
            }

            if (xd_lstat_exists(_volume, destination) != 0)
            {
                throw new FsException(FsError.AlreadyExists, $"{destination}: already exists");
            }

            RequireParentDirectory(destination);
            Check(xd_rename(_volume, source, destination), "rename", source);
            long now = Now();
            _ = xd_set_times(_volume, destination, -1, -1, now);
            TouchParent(source);
            if (FsPath.GetParent(source) != FsPath.GetParent(destination))
            {
                TouchParent(destination);
            }
        }
    }

    public void CreateSymlink(string path, string target)
    {
        path = FsPath.Normalize(path);
        if (string.IsNullOrEmpty(target) || Encoding.UTF8.GetByteCount(target) >= 4096)
        {
            throw new FsException(FsError.InvalidName, "Invalid symbolic link target.");
        }

        lock (Gate)
        {
            ThrowIfClosed();
            ThrowIfReadOnly();
            if (xd_lstat_exists(_volume, path) != 0)
            {
                throw new FsException(FsError.AlreadyExists, $"{path}: already exists");
            }

            RequireParentDirectory(path);
            Check(xd_symlink(_volume, target, path), "symlink", path);
            InitializeNew(path, Convert.ToUInt32("777", 8));
        }
    }

    public unsafe string ReadLink(string path)
    {
        path = FsPath.Normalize(path);
        lock (Gate)
        {
            ThrowIfClosed();
            byte[] buffer = new byte[4097];
            fixed (byte* p = buffer)
            {
                Check(xd_readlink(_volume, path, p, 4096, out uint length), "readlink", path);
                return Encoding.UTF8.GetString(buffer, 0, (int)Math.Min(length, 4096));
            }
        }
    }

    public void SetMode(string path, uint mode)
    {
        path = FsPath.Normalize(path);
        lock (Gate)
        {
            ThrowIfClosed();
            ThrowIfReadOnly();
            Check(xd_chmod(_volume, path, mode & 0xFFF), "chmod", path);
            _ = xd_set_times(_volume, path, -1, -1, Now());
        }
    }

    public void SetOwner(string path, uint uid, uint gid)
    {
        path = FsPath.Normalize(path);
        lock (Gate)
        {
            ThrowIfClosed();
            ThrowIfReadOnly();
            Check(xd_chown(_volume, path, uid, gid), "chown", path);
            _ = xd_set_times(_volume, path, -1, -1, Now());
        }
    }

    public void SetTimes(string path, DateTime? accessedUtc, DateTime? modifiedUtc)
    {
        path = FsPath.Normalize(path);
        static long Seconds(DateTime? t) => t is { } v ? Math.Clamp(new DateTimeOffset(DateTime.SpecifyKind(v, DateTimeKind.Utc)).ToUnixTimeSeconds(), 0, uint.MaxValue) : -1;
        lock (Gate)
        {
            ThrowIfClosed();
            ThrowIfReadOnly();
            Check(xd_set_times(_volume, path, Seconds(accessedUtc), Seconds(modifiedUtc), Now()), "utime", path);
        }
    }

    public void Flush()
    {
        lock (Gate)
        {
            if (_volume == IntPtr.Zero || IsReadOnly)
            {
                return;
            }

            Check(xd_flush(_volume), "flush", "/");
        }
    }

    public void Dispose()
    {
        lock (Gate)
        {
            if (_volume != IntPtr.Zero)
            {
                foreach (var handle in _handles.ToArray())
                {
                    handle.Dispose();
                }

                _ = xd_umount(_volume);
                _volume = IntPtr.Zero;
            }
        }

        if (_contextHandle.IsAllocated)
        {
            _contextHandle.Free();
        }

        if (_options.OwnsDevice)
        {
            _device.Dispose();
        }
    }

    /// <summary>Number of files still open (for "close files before unmounting" warnings).</summary>
    public int OpenFiles
    {
        get
        {
            lock (Gate)
            {
                return _handles.Count;
            }
        }
    }

    private sealed class ExtFileHandle(ExtFileSystem fs, string path, IntPtr file, bool canWrite) : IFileHandle
    {
        private IntPtr _file = file;
        private bool _modified;

        public string Path { get; } = path;

        public bool CanWrite { get; } = canWrite;

        public long Length
        {
            get
            {
                lock (Gate)
                {
                    ThrowIfClosed();
                    fs.Check(xd_fsize(_file, out ulong size), "fstat", Path);
                    return (long)size;
                }
            }
        }

        private void ThrowIfClosed()
        {
            ObjectDisposedException.ThrowIf(_file == IntPtr.Zero, this);
            fs.ThrowIfClosed();
        }

        public unsafe int Read(long offset, Span<byte> buffer)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(offset);

            int total = 0;
            lock (Gate)
            {
                ThrowIfClosed();
                fixed (byte* p = buffer)
                {
                    while (total < buffer.Length)
                    {
                        uint chunk = (uint)Math.Min(buffer.Length - total, 16 << 20);
                        fs.Check(xd_pread(_file, (ulong)(offset + total), p + total, chunk, out uint done), "read", Path);
                        if (done == 0)
                        {
                            break;
                        }

                        total += (int)done;
                    }
                }
            }

            return total;
        }

        public unsafe void Write(long offset, ReadOnlySpan<byte> data)
        {
            if (!CanWrite)
            {
                throw new FsException(FsError.AccessDenied, $"{Path}: opened for reading");
            }

            ArgumentOutOfRangeException.ThrowIfNegative(offset);

            lock (Gate)
            {
                ThrowIfClosed();
                fixed (byte* p = data)
                {
                    int total = 0;
                    while (total < data.Length)
                    {
                        uint chunk = (uint)Math.Min(data.Length - total, 16 << 20);
                        fs.Check(xd_pwrite(_file, (ulong)(offset + total), p + total, chunk, out uint done), "write", Path);
                        if (done == 0)
                        {
                            throw new FsException(FsError.NoSpace, $"write {Path}: no space left on the device");
                        }

                        total += (int)done;
                    }
                }

                _modified = true;
            }
        }

        public void SetLength(long length)
        {
            if (!CanWrite)
            {
                throw new FsException(FsError.AccessDenied, $"{Path}: opened for reading");
            }

            lock (Gate)
            {
                ThrowIfClosed();
                fs.Check(xd_ftruncate(_file, (ulong)length), "truncate", Path);
                _modified = true;
            }
        }

        public void Dispose()
        {
            lock (Gate)
            {
                if (_file == IntPtr.Zero)
                {
                    return;
                }

                fs._handles.Remove(this);
                if (fs._volume == IntPtr.Zero)
                {
                    _file = IntPtr.Zero;
                    return;
                }

                _ = xd_close(_file);
                _file = IntPtr.Zero;

                if (_modified)
                {
                    long now = Now();
                    _ = xd_set_times(fs._volume, Path, -1, now, now);
                    _ = xd_flush(fs._volume);
                }
            }
        }
    }
}
