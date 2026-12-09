namespace ExtDrive.Core.FileSystems;

/// <summary>Kind of a file system found on a partition.</summary>
public enum FsKind
{
    Unknown,
    Ext2,
    Ext3,
    Ext4,
    SquashFs,
    Fat,
    ExFat,
    Ntfs,
    Swap,
    F2fs,
    Btrfs,
    Xfs,
}

public enum FsEntryType
{
    Unknown,
    File,
    Directory,
    Symlink,
    CharDevice,
    BlockDevice,
    Fifo,
    Socket,
}

/// <summary>One file, directory or special file of a Linux file system.</summary>
public sealed record FsEntry
{
    public required string Name { get; init; }

    /// <summary>Absolute path inside the file system, '/' separated ("/etc/fstab").</summary>
    public required string Path { get; init; }

    public FsEntryType Type { get; init; }

    public long Size { get; init; }

    /// <summary>Permission bits (07777).</summary>
    public uint Mode { get; init; }

    public uint Uid { get; init; }

    public uint Gid { get; init; }

    public DateTime ModifiedUtc { get; init; }

    public DateTime AccessedUtc { get; init; }

    public DateTime ChangedUtc { get; init; }

    public ulong Inode { get; init; }

    public uint Links { get; init; }

    /// <summary>Major/minor of device nodes (Linux encoding).</summary>
    public uint Device { get; init; }

    public bool IsDirectory => Type == FsEntryType.Directory;

    public bool IsFile => Type == FsEntryType.File;

    public bool IsSymlink => Type == FsEntryType.Symlink;

    /// <summary>"drwxr-xr-x" style text.</summary>
    public string ModeText => FsMode.ToText(Type, Mode);
}

public enum FsError
{
    Io,
    NotFound,
    AlreadyExists,
    NotEmpty,
    NotDirectory,
    IsDirectory,
    ReadOnly,
    NoSpace,
    InvalidName,
    NotSupported,
    Corrupt,
    Busy,
    TooLarge,
    AccessDenied,
}

/// <summary>Error of a file system operation.</summary>
public class FsException : IOException
{
    public FsException(FsError error, string message, Exception? inner = null)
        : base(message, inner) => Error = error;

    public FsException(string message)
        : this(FsError.Corrupt, message)
    {
    }

    public FsException(string message, Exception inner)
        : this(FsError.Corrupt, message, inner)
    {
    }

    public FsError Error { get; }

    /// <summary>Linux errno (as returned by lwext4) to an error kind.</summary>
    public static FsError FromErrno(int errno) => errno switch
    {
        1 or 13 => FsError.AccessDenied,
        2 or 6 or 19 => FsError.NotFound,
        16 => FsError.Busy,
        17 => FsError.AlreadyExists,
        20 => FsError.NotDirectory,
        21 => FsError.IsDirectory,
        22 or 36 => FsError.InvalidName,
        27 => FsError.TooLarge,
        28 => FsError.NoSpace,
        30 => FsError.ReadOnly,
        39 => FsError.NotEmpty,
        95 => FsError.NotSupported,
        _ => FsError.Io,
    };

    public static FsException FromErrno(int errno, string operation, string path)
    {
        var error = FromErrno(errno);
        string reason = error switch
        {
            FsError.NotFound => "not found",
            FsError.AlreadyExists => "already exists",
            FsError.NotEmpty => "directory is not empty",
            FsError.NotDirectory => "not a directory",
            FsError.IsDirectory => "is a directory",
            FsError.ReadOnly => "the file system is read-only",
            FsError.NoSpace => "no space left on the device",
            FsError.InvalidName => "invalid name or argument",
            FsError.NotSupported => "not supported by this file system",
            FsError.Busy => "busy",
            FsError.TooLarge => "file too large",
            FsError.AccessDenied => "access denied",
            _ => "input/output error",
        };
        return new FsException(error, $"{operation} {path}: {reason} (errno {errno})");
    }
}

public enum FileOpenMode
{
    /// <summary>Existing file, read only.</summary>
    Read,

    /// <summary>Existing file, read and write.</summary>
    ReadWrite,

    /// <summary>New file; fails if it exists.</summary>
    CreateNew,

    /// <summary>Creates the file or truncates an existing one.</summary>
    CreateOrTruncate,

    /// <summary>Opens an existing file or creates an empty one.</summary>
    OpenOrCreate,
}

/// <summary>Open file of a <see cref="IFileSystem"/>. Positional reads and writes.</summary>
public interface IFileHandle : IDisposable
{
    string Path { get; }

    long Length { get; }

    bool CanWrite { get; }

    /// <summary>Reads at <paramref name="offset"/>; returns the number of bytes read (0 at the end).</summary>
    int Read(long offset, Span<byte> buffer);

    void Write(long offset, ReadOnlySpan<byte> data);

    void SetLength(long length);
}

/// <summary>
/// A Linux file system opened by ExtDrive. Paths are absolute and '/' separated. Implementations are thread safe
/// (operations are serialized).
/// </summary>
public interface IFileSystem : IDisposable
{
    FsKind Kind { get; }

    string Label { get; }

    bool IsReadOnly { get; }

    long TotalBytes { get; }

    long FreeBytes { get; }

    /// <summary>Allocation unit, for size-on-disk estimates.</summary>
    int BlockSize { get; }

    /// <summary>Entry of a path (symlinks are not followed); throws <see cref="FsException"/> NotFound.</summary>
    FsEntry Stat(string path);

    FsEntry? TryStat(string path);

    /// <summary>Children of a directory, without "." and "..".</summary>
    IReadOnlyList<FsEntry> List(string path);

    IFileHandle Open(string path, FileOpenMode mode);

    void CreateDirectory(string path);

    /// <summary>Removes a file, symlink or special file.</summary>
    void DeleteFile(string path);

    /// <summary>Removes a directory; with <paramref name="recursive"/> false it must be empty.</summary>
    void DeleteDirectory(string path, bool recursive);

    /// <summary>Renames or moves; fails if <paramref name="destination"/> exists.</summary>
    void Rename(string source, string destination);

    void CreateSymlink(string path, string target);

    string ReadLink(string path);

    void SetMode(string path, uint mode);

    void SetOwner(string path, uint uid, uint gid);

    void SetTimes(string path, DateTime? accessedUtc, DateTime? modifiedUtc);

    /// <summary>Writes everything cached to the device.</summary>
    void Flush();
}

/// <summary>Helpers for permission bits.</summary>
public static class FsMode
{
    public const uint TypeMask = 0xF000;

    public static FsEntryType TypeOf(uint mode) => (mode & TypeMask) switch
    {
        0x8000 => FsEntryType.File,
        0x4000 => FsEntryType.Directory,
        0xA000 => FsEntryType.Symlink,
        0x2000 => FsEntryType.CharDevice,
        0x6000 => FsEntryType.BlockDevice,
        0x1000 => FsEntryType.Fifo,
        0xC000 => FsEntryType.Socket,
        _ => FsEntryType.Unknown,
    };

    public static string ToText(FsEntryType type, uint mode)
    {
        Span<char> c = stackalloc char[10];
        c[0] = type switch
        {
            FsEntryType.Directory => 'd',
            FsEntryType.Symlink => 'l',
            FsEntryType.CharDevice => 'c',
            FsEntryType.BlockDevice => 'b',
            FsEntryType.Fifo => 'p',
            FsEntryType.Socket => 's',
            _ => '-',
        };
        const string rwx = "rwxrwxrwx";
        for (int i = 0; i < 9; i++)
        {
            c[i + 1] = (mode & (1u << (8 - i))) != 0 ? rwx[i] : '-';
        }

        if ((mode & 0x800) != 0)
        {
            c[3] = (mode & 0x40) != 0 ? 's' : 'S';
        }

        if ((mode & 0x400) != 0)
        {
            c[6] = (mode & 0x8) != 0 ? 's' : 'S';
        }

        if ((mode & 0x200) != 0)
        {
            c[9] = (mode & 0x1) != 0 ? 't' : 'T';
        }

        return new string(c);
    }

    /// <summary>Parses "755" / "0644" style octal text; null if invalid.</summary>
    public static uint? ParseOctal(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        uint value = 0;
        foreach (char ch in text.Trim())
        {
            if (ch is < '0' or > '7')
            {
                return null;
            }

            value = (value * 8) + (uint)(ch - '0');
            if (value > 0xFFF)
            {
                return null;
            }
        }

        return value;
    }

    public static string ToOctal(uint mode) => Convert.ToString(mode & 0xFFF, 8).PadLeft(4, '0');
}

/// <summary>Normalization of '/' separated paths inside a file system.</summary>
public static class FsPath
{
    public const string Root = "/";

    /// <summary>"/a/b" form: leading '/', no trailing '/', no empty or "." parts; ".." is resolved.</summary>
    public static string Normalize(string? path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return Root;
        }

        var parts = new List<string>();
        foreach (var part in path.Replace('\\', '/').Split('/'))
        {
            if (part.Length == 0 || part == ".")
            {
                continue;
            }

            if (part == "..")
            {
                if (parts.Count > 0)
                {
                    parts.RemoveAt(parts.Count - 1);
                }

                continue;
            }

            parts.Add(part);
        }

        return parts.Count == 0 ? Root : "/" + string.Join('/', parts);
    }

    public static string Combine(string directory, string name)
    {
        directory = Normalize(directory);
        return directory == Root ? "/" + name : directory + "/" + name;
    }

    public static string GetName(string path)
    {
        path = Normalize(path);
        int i = path.LastIndexOf('/');
        return path[(i + 1)..];
    }

    public static string GetParent(string path)
    {
        path = Normalize(path);
        if (path == Root)
        {
            return Root;
        }

        int i = path.LastIndexOf('/');
        return i <= 0 ? Root : path[..i];
    }

    public static bool IsRoot(string path) => Normalize(path) == Root;

    /// <summary>True if <paramref name="path"/> is <paramref name="ancestor"/> or inside it.</summary>
    public static bool IsSameOrInside(string path, string ancestor)
    {
        path = Normalize(path);
        ancestor = Normalize(ancestor);
        return ancestor == Root || path == ancestor || path.StartsWith(ancestor + "/", StringComparison.Ordinal);
    }

    /// <summary>A file name valid on Linux file systems (no '/', not empty, not "." or "..", at most 255 UTF-8 bytes).</summary>
    public static bool IsValidName(string? name) =>
        !string.IsNullOrEmpty(name) && name != "." && name != ".." && name.IndexOf('/') < 0 && name.IndexOf('\0') < 0
        && System.Text.Encoding.UTF8.GetByteCount(name) <= 255;
}
