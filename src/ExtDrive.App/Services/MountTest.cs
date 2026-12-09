using System.IO;
using System.Security.Cryptography;
using ExtDrive.Core.Fsck;
using ExtDrive.Core.Volumes;
using ExtDrive.Mount;

namespace ExtDrive.App.Services;

/// <summary>
/// "--mount-test &lt;image&gt; [session|manager]": opens an ext2/3/4 image, mounts it through WinFsp without UI — once as a drive of the
/// logon session (X:) and once through the Mount Manager (\\.\X:, as the program does) — exercises each drive with
/// ordinary Windows file APIs (create, write, random write, append, read, rename, move, copy, list, delete),
/// unmounts, checks the image with the bundled e2fsck and reads the data back read-only. Used by CI
/// (Test-Bundle.ps1). Every step is appended to %LOCALAPPDATA%\ExtDrive\mount-test.log at once, so a hang shows
/// where it happened; the exit code is the result (0 = passed). "session" or "manager" runs only that mount mode, so
/// CI can test each in a step of its own.
/// </summary>
public static class MountTest
{
    public const string Argument = "--mount-test";

    public static string LogPath => Path.Combine(SettingsService.DataFolder, "mount-test.log");

    private static void Step(string text)
    {
        try
        {
            File.AppendAllText(LogPath, $"{DateTime.Now:HH:mm:ss.fff} {text}{Environment.NewLine}");
        }
        catch (IOException)
        {
        }
    }

    public static async Task<int> RunAsync(string image, string? mode = null)
    {
        Directory.CreateDirectory(SettingsService.DataFolder);
        File.WriteAllText(LogPath, string.Empty);
        try
        {
            bool[] modes = mode?.ToLowerInvariant() switch
            {
                null or "" or "both" => [false, true],
                "session" => [false],
                "manager" => [true],
                _ => throw new ArgumentException("Mount mode must be session, manager or both: " + mode, nameof(mode)),
            };

            if (!WinFspSetup.IsInstalled)
            {
                throw new InvalidOperationException("WinFsp is not installed");
            }

            Step($"WinFsp {WinFspSetup.InstalledVersion}");
            var scanned = DeviceScanner.ScanImage(image);
            var partition = scanned.Partitions.FirstOrDefault(p => p.Probe.IsExt)
                ?? throw new InvalidOperationException("No ext file system in " + image);
            Step($"{partition.Probe.KindName} '{partition.Probe.Label}' at {partition.Source.Offset}");

            var expected = new Dictionary<string, byte[]>();
            foreach (bool mountManager in modes)
            {
                string folder = mountManager ? "Mount Manager" : "Папка с файлами";
                Step($"--- {(mountManager ? @"Mount Manager drive (\\.\X:)" : "session drive (X:)")}");
                using (var volume = OpenedVolume.Open(partition.Source, new VolumeOpenOptions()))
                {
                    Step("opened");
                    var mounter = new WinFspMounter { UseMountManager = mountManager };
                    mounter.OperationFailed += (_, ex) => Step("drive error: " + ex.Message);
                    using (var drive = mounter.Mount(volume.FileSystem, "mounttest", null))
                    {
                        Step("mounted at " + drive.MountPoint);
                        await Task.Delay(500);
                        expected[folder] = Exercise(drive.MountPoint + "\\", folder);
                        Step("unmounting");
                    }

                    Step("unmounted, closing");
                }

                Step("closed");
            }

            _ = E2fsck.FindExecutable() ?? throw new InvalidOperationException("e2fsck is not bundled");
            Step("e2fsck");
            var result = await E2fsck.RunAsync(partition.Source, FsckMode.CheckOnly);
            Step($"e2fsck exit {result.ExitCode}:\n{result.Output}");
            Assert(result.IsClean, "e2fsck reports a clean file system");

            using (var volume = OpenedVolume.Open(partition.Source, new VolumeOpenOptions { ReadOnly = true }))
            {
                foreach (var (folder, data) in expected)
                {
                    using var h = volume.FileSystem.Open($"/{folder}/big.bin", Core.FileSystems.FileOpenMode.Read);
                    var back = new byte[h.Length];
                    h.Read(0, back);
                    Assert(back.AsSpan().SequenceEqual(data), "content after remount: " + folder);
                }
            }

            Step("PASSED");
            return 0;
        }
        catch (Exception ex)
        {
            Step("FAILED: " + ex);
            return 1;
        }
    }

    /// <summary>File operations on the drive; returns the expected content of big.bin.</summary>
    private static byte[] Exercise(string root, string folder)
    {
        var big = RandomNumberGenerator.GetBytes((5 * 1024 * 1024) + 4321);
        var patch = RandomNumberGenerator.GetBytes(70_000);
        var expected = (byte[])big.Clone();
        patch.CopyTo(expected, 1_000_000);

        var info = new DriveInfo(root);
        Step($"drive: {info.DriveFormat}, {info.TotalSize} bytes, {info.AvailableFreeSpace} free");

        string dir = Path.Combine(root, folder);
        Directory.CreateDirectory(Path.Combine(dir, "sub", "deeper"));
        string file = Path.Combine(dir, "big.bin");
        File.WriteAllBytes(file, big);
        Step("written " + big.Length);

        using (var fs = new FileStream(file, FileMode.Open, FileAccess.ReadWrite))
        {
            fs.Position = 1_000_000;
            fs.Write(patch);
        }

        Assert(File.ReadAllBytes(file).AsSpan().SequenceEqual(expected), "content after random write");
        Step("random write ok");

        string text = Path.Combine(dir, "notes.txt");
        File.WriteAllText(text, "line 1\n");
        File.AppendAllText(text, "line 2\n");
        Assert(File.ReadAllText(text) == "line 1\nline 2\n", "append");
        File.Move(text, Path.Combine(dir, "sub", "renamed.txt"));
        Assert(File.Exists(Path.Combine(dir, "sub", "renamed.txt")) && !File.Exists(text), "rename/move");
        File.Copy(file, Path.Combine(dir, "sub", "deeper", "copy.bin"));
        Assert(new FileInfo(Path.Combine(dir, "sub", "deeper", "copy.bin")).Length == expected.Length, "copy");
        Step("append, move, copy ok");

        for (int i = 0; i < 200; i++)
        {
            File.WriteAllText(Path.Combine(dir, "sub", $"small-{i:D3}.txt"), i.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        Assert(Directory.GetFiles(Path.Combine(dir, "sub")).Length == 201, "listing of 201 files");
        var stamp = new DateTime(2024, 5, 6, 7, 8, 9, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(file, stamp);
        Assert(Math.Abs((File.GetLastWriteTimeUtc(file) - stamp).TotalSeconds) < 2, "last write time");
        Step("200 small files, time stamps ok");

        Directory.Delete(Path.Combine(dir, "sub"), recursive: true);
        Assert(!Directory.Exists(Path.Combine(dir, "sub")), "recursive delete");
        Step("recursive delete ok");
        return expected;
    }

    private static void Assert(bool condition, string what)
    {
        if (!condition)
        {
            throw new InvalidOperationException("Check failed: " + what);
        }
    }
}
