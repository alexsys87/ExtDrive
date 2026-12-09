using ExtDrive.Core.FileSystems;
using Fsp;
using Microsoft.Win32;

namespace ExtDrive.Mount;

/// <summary>A file system shown as a drive in Explorer; disposing unmounts it.</summary>
public interface IMountedDrive : IDisposable
{
    /// <summary>"E:".</summary>
    string MountPoint { get; }
}

/// <summary>Mounts ExtDrive file systems as Windows drives through WinFsp.</summary>
public sealed class WinFspMounter
{
    public static bool IsAvailable => WinFspSetup.IsInstalled;

    /// <summary>Program path for the drive icon in Explorer (null: WinFsp's default icon).</summary>
    public string? DriveIconPath { get; set; }

    /// <summary>
    /// Null (default): a global Mount Manager drive (\\.\X:) when possible, else a drive of this logon session.
    /// True / false: only one of the two.
    /// </summary>
    public bool? UseMountManager { get; set; }

    /// <summary>Errors of file operations on mounted drives (for the program log).</summary>
    public event EventHandler<Exception>? OperationFailed;

    /// <summary>
    /// Mounts <paramref name="fs"/> at <paramref name="driveLetter"/> (or the first free letter from Z: down).
    /// An elevated program mounts through the Mount Manager (\\.\X:) so the drive is visible to Explorer of the
    /// non-elevated user too.
    /// </summary>
    public IMountedDrive Mount(IFileSystem fs, string label, string? driveLetter)
    {
        if (!IsAvailable)
        {
            throw new InvalidOperationException("WinFsp is not installed.");
        }

        try
        {
            return MountCore(fs, label, driveLetter);
        }
        catch (TypeInitializationException ex)
        {
            throw new InvalidOperationException("WinFsp could not be loaded: " + (ex.InnerException?.Message ?? ex.Message), ex);
        }
    }

    // Separate method: WinFsp types are touched (and winfsp-x64.dll loaded) only when WinFsp exists.
    private MountedDrive MountCore(IFileSystem fs, string label, string? driveLetter)
    {
        label = string.IsNullOrWhiteSpace(label) ? fs.Kind.ToString() : label;
        label = label.Length <= 32 ? label : label[..32];
        var free = FreeLetters();
        string letter = NormalizeLetter(driveLetter) ?? (free.Count > 0 ? free[^1] : null)
            ?? throw new InvalidOperationException("There is no free drive letter.");
        if (IsLetterBusy(letter))
        {
            throw new InvalidOperationException($"The drive letter {letter} is already in use.");
        }

        var adapter = new WinFspFileSystem(fs, label);
        adapter.OperationFailed += (_, e) => OperationFailed?.Invoke(this, e);

        int status = -1;
        FileSystemHost? host = null;
        // Global Mount Manager drive first (needs administrator rights), then a drive of this logon session.
        string[] mountPoints = UseMountManager switch
        {
            true => [$@"\\.\{letter}"],
            false => [letter],
            null => [$@"\\.\{letter}", letter],
        };
        foreach (var mountPoint in mountPoints)
        {
            host = new FileSystemHost(adapter) { FileSystemName = "ExtDrive" };
            status = host.Mount(mountPoint, null, false, 0);
            if (status >= 0)
            {
                break;
            }

            host.Dispose();
            host = null;
        }

        if (host is null)
        {
            throw new InvalidOperationException($"WinFsp could not mount the drive {letter} (NTSTATUS 0x{status:X8}).");
        }

        DriveIcons.Set(letter, DriveIconPath, label);
        return new MountedDrive(host, adapter, letter);
    }

    private static string? NormalizeLetter(string? letter)
    {
        if (string.IsNullOrWhiteSpace(letter))
        {
            return null;
        }

        char c = char.ToUpperInvariant(letter.Trim()[0]);
        return c is >= 'A' and <= 'Z' ? $"{c}:" : null;
    }

    private static bool IsLetterBusy(string letter) =>
        DriveInfo.GetDrives().Any(d => d.Name.StartsWith(letter, StringComparison.OrdinalIgnoreCase));

    /// <summary>Letters D:–Z: not used by any drive now.</summary>
    public static IReadOnlyList<string> FreeLetters()
    {
        var used = DriveInfo.GetDrives().Select(d => char.ToUpperInvariant(d.Name[0])).ToHashSet();
        return [.. Enumerable.Range('D', 'Z' - 'D' + 1).Select(c => (char)c).Where(c => !used.Contains(c)).Select(c => $"{c}:")];
    }

    private sealed class MountedDrive(FileSystemHost host, WinFspFileSystem adapter, string mountPoint) : IMountedDrive
    {
        private int _disposed;

        public string MountPoint { get; } = mountPoint;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            DriveIcons.Remove(MountPoint);
            host.Unmount();
            host.Dispose();
            adapter.CloseAll();
        }
    }
}

/// <summary>Per-user drive icon and label in Explorer (HKCU\Software\Classes\Applications\Explorer.exe\Drives).</summary>
internal static class DriveIcons
{
    private const string Root = @"Software\Classes\Applications\Explorer.exe\Drives";

    public static void Set(string mountPoint, string? iconPath, string label)
    {
        if (mountPoint.Length < 1 || !char.IsLetter(mountPoint[0]))
        {
            return;
        }

        try
        {
            string key = $@"{Root}\{char.ToUpperInvariant(mountPoint[0])}";
            if (iconPath is not null)
            {
                using var icon = Registry.CurrentUser.CreateSubKey(key + @"\DefaultIcon");
                icon.SetValue(string.Empty, $"\"{iconPath}\",0");
            }

            using var lbl = Registry.CurrentUser.CreateSubKey(key + @"\DefaultLabel");
            lbl.SetValue(string.Empty, label);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException)
        {
            // Cosmetic only.
        }
    }

    public static void Remove(string mountPoint)
    {
        if (mountPoint.Length < 1 || !char.IsLetter(mountPoint[0]))
        {
            return;
        }

        try
        {
            Registry.CurrentUser.DeleteSubKeyTree($@"{Root}\{char.ToUpperInvariant(mountPoint[0])}", throwOnMissingSubKey: false);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException)
        {
        }
    }
}
