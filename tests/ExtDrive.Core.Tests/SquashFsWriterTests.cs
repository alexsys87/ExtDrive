using System.Runtime.InteropServices;
using System.Text;
using ExtDrive.Core.FileSystems;
using ExtDrive.Core.IO;
using ExtDrive.Core.SquashFs;

namespace ExtDrive.Core.Tests;

/// <summary>
/// The SquashFS writer and the edit session: images made by mksquashfs are opened, edited, rebuilt and checked with
/// unsquashfs (squashfs-tools) and with the reader.
/// </summary>
public sealed class SquashFsWriterTests
{
    private static readonly string[] OptEntries = ["app", "link", "zeros.bin"];

    [DllImport("libc", SetLastError = true)]
    private static extern int setxattr(byte[] path, byte[] name, byte[] value, nuint size, int flags);

    [DllImport("libc", SetLastError = true)]
    private static extern int link(byte[] existing, byte[] created);

    private static byte[] CString(string s) => Encoding.UTF8.GetBytes(s + "\0");

    private static bool TrySetXattr(string path, string name, string value)
    {
        if (!OperatingSystem.IsLinux())
        {
            return false;
        }

        var bytes = Encoding.UTF8.GetBytes(value);
        try
        {
            return setxattr(CString(path), CString(name), bytes, (nuint)bytes.Length, 0) == 0;
        }
        catch (DllNotFoundException)
        {
            return false;
        }
        catch (EntryPointNotFoundException)
        {
            return false;
        }
    }

    private static bool MakeTree(string root)
    {
        Directory.CreateDirectory(Path.Combine(root, "etc", "config"));
        Directory.CreateDirectory(Path.Combine(root, "usr", "lib"));
        File.WriteAllText(Path.Combine(root, "etc", "hostname"), "router\n");
        File.WriteAllText(Path.Combine(root, "etc", "config", "network"), "config interface 'lan'\n");
        File.WriteAllBytes(Path.Combine(root, "empty"), []);
        File.WriteAllBytes(Path.Combine(root, "usr", "lib", "big.bin"), Tools.RandomBytes((3 * 131072) + 777, 7));
        File.WriteAllBytes(Path.Combine(root, "usr", "lib", "copy.bin"), Tools.RandomBytes((3 * 131072) + 777, 7));
        File.WriteAllBytes(Path.Combine(root, "zeros.bin"), new byte[300_000]);
        File.WriteAllText(Path.Combine(root, "usr", "lib", "text.txt"), string.Concat(Enumerable.Repeat("compressible text ", 20000)));
        Directory.CreateDirectory(Path.Combine(root, "many"));
        for (int i = 0; i < 300; i++)
        {
            File.WriteAllText(Path.Combine(root, "many", $"entry-with-a-longer-name-{i:D4}"), i.ToString());
        }

        bool xattrs = false;
        if (!OperatingSystem.IsWindows())
        {
            File.CreateSymbolicLink(Path.Combine(root, "etc", "localtime"), "/tmp/localtime");
            File.SetUnixFileMode(Path.Combine(root, "etc", "hostname"), UnixFileMode.UserRead | UnixFileMode.UserWrite);
            Assert.Equal(0, link(CString(Path.Combine(root, "etc", "hostname")), CString(Path.Combine(root, "etc", "hostname.link"))));
            xattrs = TrySetXattr(Path.Combine(root, "etc", "config", "network"), "user.comment", "lan settings")
                && TrySetXattr(Path.Combine(root, "usr"), "user.dir", "yes");
        }

        return xattrs;
    }

    private static string? Mksquashfs(TempDir dir, string root, string compressor, params string[] options)
    {
        var mksquashfs = Tools.Find("mksquashfs", required: OperatingSystem.IsLinux());
        if (mksquashfs is null)
        {
            return null;
        }

        var image = dir.File($"src-{Guid.NewGuid():N}.sqfs");
        var (code, output) = Tools.Run(mksquashfs, [root, image, "-noappend", "-quiet", "-comp", compressor, .. options]);
        if (code != 0 && output.Contains("not supported", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        Assert.True(code == 0, output);
        return image;
    }

    private static (SquashFsWriter Writer, SquashTreeNode Tree) Rebuild(SquashFsEditor editor, string output)
    {
        var tree = editor.BuildTree();
        using var stream = new FileStream(output, FileMode.Create, FileAccess.ReadWrite);
        var writer = SquashFsWriter.Write(tree, stream, editor.Lower.Settings.ForWriting(out _));
        Assert.Equal(stream.Length, writer.BytesWritten);
        Assert.Equal(0, writer.BytesWritten % 4096);
        return (writer, tree);
    }

    /// <summary>"unsquashfs -lln" listing without the directory sizes (those depend on how headers are split).</summary>
    private static List<string> Listing(string image)
    {
        var unsquashfs = Tools.Find("unsquashfs", required: OperatingSystem.IsLinux())!;
        var (code, output) = Tools.Run(unsquashfs, "-lln", "-d", "", image);
        Assert.True(code == 0, output);
        var result = new List<string>();
        foreach (var line in output.Split('\n'))
        {
            var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 6 || parts[0].Length != 10)
            {
                continue;
            }

            if (parts[0][0] == 'd')
            {
                parts[2] = "-";
            }

            result.Add(string.Join(' ', parts));
        }

        return result;
    }

    private static void Extract(string image, string target)
    {
        var unsquashfs = Tools.Find("unsquashfs", required: OperatingSystem.IsLinux())!;
        var (code, output) = Tools.Run(unsquashfs, "-no-xattrs", "-d", target, image);
        Assert.True(code == 0, output);
    }

    private static void AssertSameFiles(string expectedRoot, string actualRoot)
    {
        var expected = Directory.GetFileSystemEntries(expectedRoot, "*", SearchOption.AllDirectories)
            .Select(p => Path.GetRelativePath(expectedRoot, p)).Order(StringComparer.Ordinal).ToList();
        var actual = Directory.GetFileSystemEntries(actualRoot, "*", SearchOption.AllDirectories)
            .Select(p => Path.GetRelativePath(actualRoot, p)).Order(StringComparer.Ordinal).ToList();
        Assert.Equal(expected, actual);
        foreach (var rel in expected)
        {
            var e = new FileInfo(Path.Combine(expectedRoot, rel));
            var a = new FileInfo(Path.Combine(actualRoot, rel));
            if (e.LinkTarget is not null)
            {
                Assert.Equal(e.LinkTarget, a.LinkTarget);
            }
            else if (!e.Attributes.HasFlag(FileAttributes.Directory))
            {
                Assert.True(File.ReadAllBytes(e.FullName).AsSpan().SequenceEqual(File.ReadAllBytes(a.FullName)), rel);
            }
        }
    }

    [Theory]
    [InlineData("gzip")]
    [InlineData("gzip", "-Xcompression-level", "4")]
    [InlineData("gzip", "-no-fragments", "-b", "65536")]
    [InlineData("xz")]
    [InlineData("xz", "-Xbcj", "x86,arm")]
    [InlineData("xz", "-Xdict-size", "50%")]
    [InlineData("lzo")]
    [InlineData("lz4")]
    [InlineData("lz4", "-Xhc")]
    [InlineData("zstd")]
    [InlineData("zstd", "-Xcompression-level", "3")]
    [InlineData("gzip", "-no-exports", "-no-duplicates", "-b", "4096")]
    public void Unchanged_image_rebuilds_with_the_same_settings_and_content(string compressor, params string[] options)
    {
        using var dir = new TempDir();
        var root = Path.Combine(dir.Path, "root");
        bool xattrs = MakeTree(root);
        var image = Mksquashfs(dir, root, compressor, options);
        if (image is null)
        {
            return;
        }

        using var device = new FileBlockDevice(image, writable: false);
        using var lower = SquashFsFileSystem.Open(device);
        using var editor = new SquashFsEditor(lower, 64 << 20);
        Assert.False(editor.IsModified);
        var output = dir.File("rebuilt.sqfs");
        var (writer, tree) = Rebuild(editor, output);

        Assert.Equal(Listing(image), Listing(output));
        Extract(output, Path.Combine(dir.Path, "out"));
        AssertSameFiles(root, Path.Combine(dir.Path, "out"));

        using var device2 = new FileBlockDevice(output, writable: false);
        using var rebuilt = SquashFsFileSystem.Open(device2);
        var a = lower.Settings;
        var b = rebuilt.Settings;
        Assert.Equal(a.Compressor, b.Compressor);
        Assert.Equal(a.BlockSize, b.BlockSize);
        Assert.Equal(a.GzipLevel, b.GzipLevel);
        Assert.Equal(a.ZstdLevel, b.ZstdLevel);
        Assert.Equal(a.XzFilters, b.XzFilters);
        Assert.Equal(a.XzDictionarySize == a.BlockSize ? 0 : a.XzDictionarySize, b.XzDictionarySize == b.BlockSize ? 0 : b.XzDictionarySize);
        Assert.Equal(a.NoFragments, b.NoFragments);
        Assert.Equal(a.Exportable, b.Exportable);
        Assert.Equal(a.Deduplicate, b.Deduplicate);
        Assert.Equal(writer.BytesUsed, rebuilt.BytesUsed);

        // The hard link stays one inode.
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(rebuilt.Stat("/etc/hostname").Inode, rebuilt.Stat("/etc/hostname.link").Inode);
            Assert.Equal(2u, rebuilt.Stat("/etc/hostname").Links);
        }

        if (xattrs)
        {
            Assert.Equal("lan settings", Encoding.UTF8.GetString(Assert.Single(rebuilt.ReadXattrs("/etc/config/network"), x => x.Key == "user.comment").Value));
            Assert.Equal("yes", Encoding.UTF8.GetString(Assert.Single(rebuilt.ReadXattrs("/usr"), x => x.Key == "user.dir").Value));
            Assert.Empty(rebuilt.ReadXattrs("/etc/hostname"));
        }

        // Every file's content hash recorded by the writer matches what the new image returns.
        foreach (var node in tree.Walk().Where(n => n.Inode.Type == FsEntryType.File))
        {
            using var h = rebuilt.Open(node.Path, FileOpenMode.Read);
            using var s = new FileHandleStream(h);
            Assert.Equal(writer.ContentHashes[node.Inode], System.Security.Cryptography.SHA256.HashData(s));
        }
    }

    [Theory]
    [InlineData("gzip")]
    [InlineData("xz")]
    [InlineData("zstd")]
    public void Edits_are_staged_and_written_into_the_new_image(string compressor)
    {
        using var dir = new TempDir();
        var root = Path.Combine(dir.Path, "root");
        MakeTree(root);
        var image = Mksquashfs(dir, root, compressor);
        if (image is null)
        {
            return;
        }

        using var device = new FileBlockDevice(image, writable: false);
        using var lower = SquashFsFileSystem.Open(device);
        using var editor = new SquashFsEditor(lower, 64 << 20);
        int changes = 0;
        editor.Changed += (_, _) => changes++;
        long freeBefore = editor.FreeBytes;

        // new directory and files
        editor.CreateDirectory("/opt");
        editor.CreateDirectory("/opt/app");
        var payload = Tools.RandomBytes(500_000, 42);
        using (var h = editor.Open("/opt/app/payload.bin", FileOpenMode.CreateNew))
        {
            h.Write(0, payload);
        }

        Assert.Throws<FsException>(() => editor.Open("/opt/app/payload.bin", FileOpenMode.CreateNew));
        Assert.True(editor.FreeBytes < freeBefore);

        // change an existing file (copy on write), append to another
        using (var h = editor.Open("/etc/hostname", FileOpenMode.CreateOrTruncate))
        {
            h.Write(0, Encoding.UTF8.GetBytes("edited\n"));
        }

        using (var h = editor.Open("/etc/config/network", FileOpenMode.ReadWrite))
        {
            h.Write(h.Length, Encoding.UTF8.GetBytes("option proto 'static'\n"));
        }

        // delete, rename, metadata
        editor.DeleteFile("/usr/lib/copy.bin");
        editor.DeleteDirectory("/many", recursive: true);
        editor.Rename("/usr/lib", "/usr/lib2");
        editor.Rename("/zeros.bin", "/opt/zeros.bin");
        editor.CreateSymlink("/opt/link", "app/payload.bin");
        editor.SetMode("/opt/app/payload.bin", Convert.ToUInt32("755", 8));
        editor.SetOwner("/opt/app", 1000, 1001);
        var when = new DateTime(2020, 5, 6, 7, 8, 9, DateTimeKind.Utc);
        editor.SetTimes("/opt/app/payload.bin", null, when);
        Assert.Throws<FsException>(() => editor.Rename("/usr", "/usr/lib2/inside"));
        Assert.Throws<FsException>(() => editor.DeleteDirectory("/etc", recursive: false));
        Assert.True(editor.IsModified);
        Assert.True(changes > 0);

        // the editor shows the result
        Assert.Equal("edited\n", Encoding.UTF8.GetString(ReadAll(editor, "/etc/hostname")));
        Assert.Equal("edited\n", Encoding.UTF8.GetString(ReadAll(editor, "/etc/hostname.link"))); // hard link shares the content
        Assert.Null(editor.TryStat("/many"));
        Assert.NotNull(editor.TryStat("/usr/lib2/big.bin"));
        Assert.Null(editor.TryStat("/usr/lib"));
        Assert.Equal(payload, ReadAll(editor, "/opt/app/payload.bin"));
        Assert.Equal(OptEntries, editor.List("/opt").Select(e => e.Name));

        var output = dir.File("edited.sqfs");
        Rebuild(editor, output);
        using var device2 = new FileBlockDevice(output, writable: false);
        using var fs = SquashFsFileSystem.Open(device2);
        Assert.Equal(compressor, fs.Compression);
        Assert.Equal(payload, ReadAll(fs, "/opt/app/payload.bin"));
        Assert.Equal("edited\n", Encoding.UTF8.GetString(ReadAll(fs, "/etc/hostname")));
        Assert.Equal(fs.Stat("/etc/hostname").Inode, fs.Stat("/etc/hostname.link").Inode);
        Assert.EndsWith("option proto 'static'\n", Encoding.UTF8.GetString(ReadAll(fs, "/etc/config/network")));
        Assert.Null(fs.TryStat("/many"));
        Assert.Null(fs.TryStat("/usr/lib/copy.bin"));
        Assert.Equal(File.ReadAllBytes(Path.Combine(root, "usr", "lib", "big.bin")), ReadAll(fs, "/usr/lib2/big.bin"));
        Assert.Equal(new byte[300_000], ReadAll(fs, "/opt/zeros.bin"));
        Assert.Equal("app/payload.bin", fs.ReadLink("/opt/link"));
        Assert.Equal(Convert.ToUInt32("755", 8), fs.Stat("/opt/app/payload.bin").Mode);
        Assert.Equal(when, fs.Stat("/opt/app/payload.bin").ModifiedUtc);
        Assert.Equal(1000u, fs.Stat("/opt/app").Uid);
        Assert.Equal(1001u, fs.Stat("/opt/app").Gid);

        if (Tools.Find("unsquashfs", required: OperatingSystem.IsLinux()) is not null)
        {
            var target = Path.Combine(dir.Path, "out");
            Extract(output, target);
            Assert.Equal(payload, File.ReadAllBytes(Path.Combine(target, "opt", "app", "payload.bin")));
        }

        // Discard goes back to the original content.
        editor.Discard();
        Assert.False(editor.IsModified);
        Assert.Equal("router\n", Encoding.UTF8.GetString(ReadAll(editor, "/etc/hostname")));
        Assert.NotNull(editor.TryStat("/many/entry-with-a-longer-name-0001"));
        Assert.Null(editor.TryStat("/opt"));
    }

    [Fact]
    public void Writer_builds_an_image_from_a_tree_without_a_source_image()
    {
        var root = new SquashTreeNode(string.Empty, new SquashTreeInode { Type = FsEntryType.Directory, Mode = Convert.ToUInt32("755", 8) });
        var data = Tools.RandomBytes(1_000_000, 3);
        var dev = root.Add(new SquashTreeNode("dev", new SquashTreeInode { Type = FsEntryType.Directory, Mode = Convert.ToUInt32("755", 8) }));
        dev.Add(new SquashTreeNode("null", new SquashTreeInode { Type = FsEntryType.CharDevice, Mode = Convert.ToUInt32("666", 8), Device = (1 << 8) | 3 }));
        dev.Add(new SquashTreeNode("fifo", new SquashTreeInode { Type = FsEntryType.Fifo, Mode = Convert.ToUInt32("644", 8) }));
        root.Add(new SquashTreeNode("data", new SquashTreeInode { Type = FsEntryType.File, Mode = Convert.ToUInt32("644", 8), Size = data.Length, OpenData = () => new MemoryStream(data), MTime = 1_600_000_000 }));
        Assert.Throws<FsException>(() => root.Add(new SquashTreeNode("a/b", new SquashTreeInode { Type = FsEntryType.Directory })));

        foreach (var compressor in new[] { SquashFsCompressor.Gzip, SquashFsCompressor.Xz, SquashFsCompressor.Lzo, SquashFsCompressor.Lz4, SquashFsCompressor.Zstd })
        {
            using var stream = new MemoryStream();
            var writer = SquashFsWriter.Write(root, stream, new SquashFsSettings { Compressor = compressor, BlockSize = 65536 });
            using var fs = SquashFsFileSystem.Open(new MemoryBlockDevice(stream.ToArray()), ownsDevice: true);
            Assert.Equal(data, ReadAll(fs, "/data"));
            Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1_600_000_000).UtcDateTime, fs.Stat("/data").ModifiedUtc);
            Assert.Equal(FsEntryType.CharDevice, fs.Stat("/dev/null").Type);
            Assert.Equal((1u << 8) | 3, fs.Stat("/dev/null").Device);
            Assert.Equal(FsEntryType.Fifo, fs.Stat("/dev/fifo").Type);
            Assert.True(writer.BytesUsed < data.Length + 8192);
        }

        Assert.Throws<FsException>(() => SquashFsWriter.Write(root, new MemoryStream(), new SquashFsSettings { Compressor = SquashFsCompressor.Lzma }));
        Assert.Throws<FsException>(() => SquashFsWriter.Write(root, new MemoryStream(), new SquashFsSettings { BlockSize = 3000 }));
    }

    [Fact]
    public void Legacy_lzma_is_rebuilt_as_xz_with_a_warning()
    {
        var s = new SquashFsSettings { Compressor = SquashFsCompressor.Lzma, BlockSize = 131072 }.ForWriting(out var warning);
        Assert.Equal(SquashFsCompressor.Xz, s.Compressor);
        Assert.NotNull(warning);
        new SquashFsSettings { Compressor = SquashFsCompressor.Zstd }.ForWriting(out warning);
        Assert.Null(warning);
    }

    private static byte[] ReadAll(IFileSystem fs, string path)
    {
        using var h = fs.Open(path, FileOpenMode.Read);
        var data = new byte[h.Length];
        int n = h.Read(0, data);
        Assert.Equal(data.Length, n);
        return data;
    }
}
