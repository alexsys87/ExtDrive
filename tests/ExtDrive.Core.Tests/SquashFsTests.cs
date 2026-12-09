using ExtDrive.Core.FileSystems;
using ExtDrive.Core.IO;
using ExtDrive.Core.SquashFs;

namespace ExtDrive.Core.Tests;

/// <summary>Images made by mksquashfs (squashfs-tools; installed on the Linux CI runner) are read back and compared.</summary>
public sealed class SquashFsTests
{
    private static void MakeTree(string root)
    {
        Directory.CreateDirectory(Path.Combine(root, "etc", "deep", "er"));
        File.WriteAllText(Path.Combine(root, "etc", "hostname"), "router\n");
        File.WriteAllBytes(Path.Combine(root, "empty"), []);
        File.WriteAllBytes(Path.Combine(root, "big.bin"), Tools.RandomBytes((3 * 131072) + 777, 7));
        File.WriteAllBytes(Path.Combine(root, "exact.bin"), Tools.RandomBytes(131072, 8));
        File.WriteAllBytes(Path.Combine(root, "zeros.bin"), new byte[300_000]);
        File.WriteAllBytes(Path.Combine(root, "etc", "deep", "er", "файл.txt"), Tools.RandomBytes(4000, 9));
        Directory.CreateDirectory(Path.Combine(root, "many"));
        for (int i = 0; i < 400; i++)
        {
            File.WriteAllText(Path.Combine(root, "many", $"n{i:D4}"), i.ToString());
        }

        if (!OperatingSystem.IsWindows())
        {
            File.CreateSymbolicLink(Path.Combine(root, "link"), "etc/hostname");
            File.SetUnixFileMode(Path.Combine(root, "etc", "hostname"), UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    private static void Compare(IFileSystem fs, string root, string path)
    {
        foreach (var entry in fs.List(path))
        {
            string local = Path.Combine(root, entry.Path.TrimStart('/').Replace('/', Path.DirectorySeparatorChar));
            switch (entry.Type)
            {
                case FsEntryType.Directory:
                    Assert.True(Directory.Exists(local), local);
                    Compare(fs, root, entry.Path);
                    break;
                case FsEntryType.File:
                    var expected = File.ReadAllBytes(local);
                    Assert.Equal(expected.Length, entry.Size);
                    using (var h = fs.Open(entry.Path, FileOpenMode.Read))
                    {
                        var data = new byte[expected.Length + 10];
                        int n = h.Read(0, data);
                        Assert.Equal(expected.Length, n);
                        Assert.True(expected.AsSpan().SequenceEqual(data.AsSpan(0, n)), entry.Path);

                        // reads at odd offsets cross block boundaries
                        if (expected.Length > 140_000)
                        {
                            var part = new byte[70_000];
                            Assert.Equal(part.Length, h.Read(100_000, part));
                            Assert.True(expected.AsSpan(100_000, part.Length).SequenceEqual(part));
                        }
                    }

                    break;
                case FsEntryType.Symlink:
                    Assert.Equal(new FileInfo(local).LinkTarget, fs.ReadLink(entry.Path));
                    break;
            }
        }

        int count = Directory.GetFileSystemEntries(Path.Combine(root, path.TrimStart('/').Replace('/', Path.DirectorySeparatorChar))).Length;
        Assert.Equal(count, fs.List(path).Count);
    }

    [Theory]
    [InlineData("gzip", "")]
    [InlineData("gzip", "-no-fragments")]
    [InlineData("gzip", "-always-use-fragments -b 4096")]
    [InlineData("xz", "")]
    [InlineData("xz", "-Xbcj x86")]
    [InlineData("lzo", "")]
    [InlineData("lz4", "")]
    [InlineData("zstd", "")]
    [InlineData("gzip", "-noI -noD -noF")]
    public void Image_made_by_mksquashfs_reads_back(string compressor, string options)
    {
        var mksquashfs = Tools.Find("mksquashfs", required: OperatingSystem.IsLinux());
        if (mksquashfs is null)
        {
            return;
        }

        using var dir = new TempDir();
        var root = Path.Combine(dir.Path, "root");
        MakeTree(root);
        var image = dir.File("test.sqfs");
        var args = new List<string> { root, image, "-noappend", "-quiet", "-comp", compressor };
        args.AddRange(options.Split(' ', StringSplitOptions.RemoveEmptyEntries));
        var (code, output) = Tools.Run(mksquashfs, [.. args]);
        if (code != 0 && output.Contains("not supported", StringComparison.OrdinalIgnoreCase))
        {
            return; // compressor not built into this mksquashfs
        }

        Assert.True(code == 0, output);

        using var device = new FileBlockDevice(image, writable: false);
        Assert.Equal(FsKind.SquashFs, FsProbe.Probe(device).Kind);
        using var fs = SquashFsFileSystem.Open(device);
        Assert.True(fs.IsReadOnly);
        Assert.Equal(compressor, fs.Compression);
        Compare(fs, root, "/");
        Assert.Equal("router\n", System.Text.Encoding.UTF8.GetString(Read(fs, "/etc/hostname")));
        Assert.Throws<FsException>(() => fs.CreateDirectory("/x"));
        Assert.Null(fs.TryStat("/missing/file"));
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(Convert.ToUInt32("600", 8), fs.Stat("/etc/hostname").Mode);
        }
    }

    private static byte[] Read(SquashFsFileSystem fs, string path)
    {
        using var h = fs.Open(path, FileOpenMode.Read);
        var data = new byte[h.Length];
        h.Read(0, data);
        return data;
    }
}
