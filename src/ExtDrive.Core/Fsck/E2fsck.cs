using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using ExtDrive.Core.Volumes;

namespace ExtDrive.Core.Fsck;

public enum FsckMode
{
    /// <summary>Full check, nothing is changed (e2fsck -f -n).</summary>
    CheckOnly,

    /// <summary>Full check, every problem is fixed (e2fsck -f -y).</summary>
    Repair,

    /// <summary>Only replays the journal after an unsafe removal (e2fsck -E journal_only).</summary>
    ReplayJournal,
}

/// <summary>Progress line of e2fsck -C: pass 1–5 and the position inside the pass.</summary>
public sealed record FsckProgress(int Pass, long Current, long Max)
{
    /// <summary>0..1 over all five passes.</summary>
    public double Overall => Math.Clamp(((Pass - 1) + (Max > 0 ? (double)Current / Max : 0)) / 5.0, 0, 1);
}

public sealed record FsckResult(int ExitCode, string Output)
{
    /// <summary>No problems found (or the requested operation completed without changes being needed).</summary>
    public bool IsClean => ExitCode == 0;

    /// <summary>Problems were found and corrected.</summary>
    public bool Corrected => (ExitCode & 1) != 0;

    /// <summary>Problems remain (always the case when problems are found in check-only mode).</summary>
    public bool Uncorrected => (ExitCode & 4) != 0;

    /// <summary>e2fsck could not do its work (operational error, usage error, canceled).</summary>
    public bool Failed => (ExitCode & (8 | 16 | 32 | 128)) != 0 || ExitCode < 0;
}

/// <summary>
/// Runs e2fsck from e2fsprogs. On Windows it is the Cygwin build shipped in the "tools" folder next to the program
/// (e2fsck.exe + cygwin1.dll); on Linux (tests) the system one.
/// </summary>
public static partial class E2fsck
{
    private static readonly string[] SystemDirectories = ["/sbin", "/usr/sbin", "/usr/local/sbin"];

    [GeneratedRegex(@"^(\d+) (\d+) (\d+) \S+$")]
    private static partial Regex ProgressLine();

    /// <summary>Path of e2fsck, or null if it is missing.</summary>
    public static string? FindExecutable()
    {
        if (OperatingSystem.IsWindows())
        {
            var path = Path.Combine(AppContext.BaseDirectory, "tools", "e2fsck.exe");
            return File.Exists(path) ? path : null;
        }

        foreach (var dir in SystemDirectories
                     .Concat((Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(':', StringSplitOptions.RemoveEmptyEntries)))
        {
            var path = Path.Combine(dir, "e2fsck");
            if (File.Exists(path))
            {
                return path;
            }
        }

        return null;
    }

    /// <summary>Cygwin device name of a Windows disk: 0 → /dev/sda, 25 → /dev/sdz, 26 → /dev/sdaa.</summary>
    public static string CygwinDisk(int number)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(number);

        string letters = number < 26
            ? ((char)('a' + number)).ToString()
            : $"{(char)('a' + (number / 26) - 1)}{(char)('a' + (number % 26))}";
        return "/dev/sd" + letters;
    }

    /// <summary>"C:\dir\x.img" → "/cygdrive/c/dir/x.img"; UNC paths → "//server/share/...".</summary>
    public static string CygwinPath(string windowsPath)
    {
        var full = Path.GetFullPath(windowsPath);
        if (full.Length >= 2 && full[1] == ':')
        {
            return "/cygdrive/" + char.ToLowerInvariant(full[0]) + full[2..].Replace('\\', '/');
        }

        return full.Replace('\\', '/');
    }

    /// <summary>The device argument of e2fsck for a volume (with the io option "offset" for partitions).</summary>
    public static string DeviceArgument(VolumeSource source, bool windows)
    {
        string device = source.ImagePath is { } image
            ? (windows ? CygwinPath(image) : image)
            : CygwinDisk(source.DiskNumber);
        return source.Offset > 0 ? $"{device}?offset={source.Offset}" : device;
    }

    public static IReadOnlyList<string> Arguments(VolumeSource source, FsckMode mode, bool windows)
    {
        var args = new List<string>();
        switch (mode)
        {
            case FsckMode.CheckOnly:
                args.AddRange(["-f", "-n"]);
                break;
            case FsckMode.Repair:
                args.AddRange(["-f", "-y"]);
                break;
            case FsckMode.ReplayJournal:
                args.AddRange(["-y", "-E", "journal_only"]);
                break;
        }

        args.AddRange(["-C", "2"]);
        args.Add(DeviceArgument(source, windows));
        return args;
    }

    /// <summary>
    /// Runs e2fsck on the volume. The volume must not be open in ExtDrive (and, for disks, the caller keeps the
    /// Windows volumes locked). Output lines are passed to <paramref name="output"/> as they arrive.
    /// </summary>
    public static async Task<FsckResult> RunAsync(
        VolumeSource source,
        FsckMode mode,
        IProgress<FsckProgress>? progress = null,
        Action<string>? output = null,
        string? executable = null,
        CancellationToken cancellationToken = default)
    {
        executable ??= FindExecutable() ?? throw new FileNotFoundException("e2fsck was not found.");
        bool windows = OperatingSystem.IsWindows();
        var info = new ProcessStartInfo(executable)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            WorkingDirectory = Path.GetDirectoryName(executable) ?? Environment.CurrentDirectory,
        };
        foreach (var arg in Arguments(source, mode, windows))
        {
            info.ArgumentList.Add(arg);
        }

        info.Environment["LANG"] = "C";
        info.Environment["LC_ALL"] = "C";
        if (windows)
        {
            info.Environment["CYGWIN"] = "nodosfilewarning";
        }

        var text = new StringBuilder();
        void Line(string? line)
        {
            if (line is null)
            {
                return;
            }

            var m = ProgressLine().Match(line);
            if (m.Success)
            {
                progress?.Report(new FsckProgress(
                    int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture),
                    long.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture),
                    long.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture)));
                return;
            }

            lock (text)
            {
                text.AppendLine(line);
            }

            output?.Invoke(line);
        }

        using var process = new Process { StartInfo = info, EnableRaisingEvents = true };
        process.OutputDataReceived += (_, e) => Line(e.Data);
        process.ErrorDataReceived += (_, e) => Line(e.Data);
        process.Start();
        process.StandardInput.Close();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        try
        {
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
            }

            throw;
        }

        process.WaitForExit(); // flushes the redirected streams
        lock (text)
        {
            return new FsckResult(process.ExitCode, text.ToString());
        }
    }
}
