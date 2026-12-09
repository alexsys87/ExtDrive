using System.Diagnostics;
using ExtDrive.Core.Ext;
using ExtDrive.Core.Fsck;

namespace ExtDrive.Core.Tests;

/// <summary>
/// External tools for the tests: mke2fs/e2fsck (Linux: system ones; Windows: the Cygwin builds next to the tests)
/// and mksquashfs. CI sets EXTDRIVE_REQUIRE_NATIVE=1 so that missing tools fail instead of skipping.
/// </summary>
internal static class Tools
{
    public static bool Required => Environment.GetEnvironmentVariable("EXTDRIVE_REQUIRE_NATIVE") == "1";

    /// <summary>True if the native library loads; throws in CI when it does not.</summary>
    public static bool NativeAvailable()
    {
        if (ExtFileSystem.IsNativeAvailable(out var error))
        {
            return true;
        }

        if (Required)
        {
            throw new InvalidOperationException("extdrive_native is required: " + error);
        }

        return false;
    }

    public static string? Find(string name, bool required = true)
    {
        if (OperatingSystem.IsWindows())
        {
            var path = Path.Combine(AppContext.BaseDirectory, "tools", name + ".exe");
            if (File.Exists(path))
            {
                return path;
            }
        }
        else
        {
            foreach (var dir in new[] { "/sbin", "/usr/sbin", "/usr/bin", "/bin", "/usr/local/bin" })
            {
                var path = Path.Combine(dir, name);
                if (File.Exists(path))
                {
                    return path;
                }
            }
        }

        if (required && Required)
        {
            throw new InvalidOperationException($"{name} is required for the tests but was not found.");
        }

        return null;
    }

    public static string ImageArgument(string path) => OperatingSystem.IsWindows() ? E2fsck.CygwinPath(path) : path;

    public static (int Code, string Output) Run(string tool, params string[] args)
    {
        var info = new ProcessStartInfo(tool)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var a in args)
        {
            info.ArgumentList.Add(a);
        }

        info.Environment["LANG"] = "C";
        var conf = Path.Combine(Path.GetDirectoryName(tool) ?? ".", "mke2fs.conf");
        if (OperatingSystem.IsWindows() && File.Exists(conf))
        {
            info.Environment["MKE2FS_CONFIG"] = E2fsck.CygwinPath(conf);
            info.Environment["CYGWIN"] = "nodosfilewarning";
        }

        using var p = Process.Start(info)!;
        var stdout = p.StandardOutput.ReadToEndAsync();
        var stderr = p.StandardError.ReadToEndAsync();
        p.WaitForExit();
        return (p.ExitCode, stdout.Result + stderr.Result);
    }

    /// <summary>Creates an empty ext file system image; null when mke2fs is missing (outside CI).</summary>
    public static string? CreateExt(TempDir dir, string type, int sizeMb = 64, params string[] extra)
    {
        var mke2fs = Find("mke2fs");
        if (mke2fs is null)
        {
            return null;
        }

        var image = dir.File($"{type}-{Guid.NewGuid():N}.img");
        using (var f = File.Create(image))
        {
            f.SetLength(sizeMb * 1024L * 1024L);
        }

        var args = new List<string> { "-q", "-F", "-t", type, "-L", "testvol" };
        args.AddRange(extra);
        args.Add(ImageArgument(image));
        var (code, output) = Run(mke2fs, [.. args]);
        Assert.True(code == 0, $"mke2fs failed ({code}): {output}");
        return image;
    }

    public static byte[] RandomBytes(int count, int seed)
    {
        var data = new byte[count];
        new Random(seed).NextBytes(data);
        return data;
    }
}
