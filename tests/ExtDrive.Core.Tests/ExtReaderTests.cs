using System.Security.Cryptography;
using System.Text;
using ExtDrive.Core.Ext;
using ExtDrive.Core.FileSystems;
using ExtDrive.Core.IO;
using ExtDrive.Core.Volumes;

namespace ExtDrive.Core.Tests;

/// <summary>
/// ExtReader, the C# read-only reader for file systems lwext4 does not open (inline_data, casefold, large_dir,
/// ea_inode): images made by mke2fs -d are compared with their source folder, with lwext4, and an unreplayed journal
/// left by debugfs with the same image recovered by e2fsck.
/// </summary>
public class ExtReaderTests
{
    public static TheoryData<string> ReaderOnlyFeatures => new()
    {
        "inline_data",
        "casefold",
        "large_dir",
        "ea_inode",
        "inline_data,casefold,large_dir,ea_inode",
    };

    [Theory]
    [MemberData(nameof(ReaderOnlyFeatures))]
    public void Partitions_lwext4_does_not_open_are_opened_read_only_by_ExtReader(string features)
    {
        using var dir = new TempDir();
        var image = Tools.CreateExt(dir, "ext4", 64, "-O", features);
        if (image is null)
        {
            return;
        }

        var sb = Probe(image);
        Assert.True(sb.CanOpen);
        Assert.False(sb.NativeCanOpen);
        Assert.True(sb.NeedsManagedReader);
        Assert.False(sb.CanWrite);
        Assert.Empty(sb.UnsupportedFeatures);
        Assert.Equal(features.Split(',').Order(), sb.ManagedReadFeatures.Order());
        Assert.Subset(sb.ReadOnlyFeatures.ToHashSet(), sb.ManagedReadFeatures.ToHashSet());

        var source = new VolumeSource { ImagePath = image, Length = new FileInfo(image).Length };
        using (var volume = OpenedVolume.Open(source, new VolumeOpenOptions { ReadOnly = false }))
        {
            var fs = Assert.IsType<ExtReader>(volume.FileSystem);
            Assert.True(fs.IsReadOnly);
            Assert.Equal(FsKind.Ext4, fs.Kind);
            Assert.Equal("testvol", fs.Label);
            Assert.Contains(fs.List("/"), e => e.Name == "lost+found" && e.IsDirectory);
            var error = Assert.Throws<FsException>(() => fs.CreateDirectory("/new"));
            Assert.Equal(FsError.ReadOnly, error.Error);
            Assert.Throws<FsException>(() => fs.Open("/lost+found/x", FileOpenMode.CreateNew));
        }

        if (Tools.NativeAvailable())
        {
            using var device = new FileBlockDevice(image, writable: false);
            var error = Assert.Throws<FsException>(() => ExtFileSystem.Open(device));
            Assert.Equal(FsError.NotSupported, error.Error);
        }
    }

    [Fact]
    public void Encrypted_file_systems_are_still_refused()
    {
        using var dir = new TempDir();
        var image = Tools.CreateExt(dir, "ext4", 64, "-O", "encrypt");
        if (image is null)
        {
            return;
        }

        var sb = Probe(image);
        Assert.False(sb.CanOpen);
        Assert.Equal(["encrypt"], sb.UnsupportedFeatures);

        using var device = new FileBlockDevice(image, writable: false);
        var error = Assert.Throws<FsException>(() => ExtReader.Open(device));
        Assert.Equal(FsError.NotSupported, error.Error);
    }

    [Theory]
    [MemberData(nameof(ReaderOnlyFeatures))]
    public void Reader_shows_what_mke2fs_wrote(string features)
    {
        using var dir = new TempDir();
        var source = BuildSource(dir);
        var image = Tools.CreateExt(dir, "ext4", 64, "-O", features, "-d", Tools.ImageArgument(source));
        if (image is null)
        {
            return;
        }

        using var device = new FileBlockDevice(image, writable: false);
        using var fs = ExtReader.Open(device);
        Assert.False(fs.JournalReplayed);
        Assert.False(fs.JournalPending);
        Assert.Equal(DumpSource(source), Dump(fs, withMetadata: false));

        // Positional reads in the middle of a file, across blocks, and past its end.
        var big = File.ReadAllBytes(Path.Combine(source, "big.bin"));
        using var handle = fs.Open("/big.bin", FileOpenMode.Read);
        Assert.False(handle.CanWrite);
        var part = new byte[10000];
        Assert.Equal(part.Length, handle.Read(5000, part));
        Assert.Equal(big.AsSpan(5000, part.Length).ToArray(), part);
        Assert.Equal(100, handle.Read(big.Length - 100, part));
        Assert.Equal(0, handle.Read(big.Length, part));

        Assert.Null(fs.TryStat("/missing"));
        Assert.Null(fs.TryStat("/small.txt/below"));
        Assert.Equal(FsError.NotDirectory, Assert.Throws<FsException>(() => fs.List("/small.txt")).Error);
        Assert.Equal(FsError.IsDirectory, Assert.Throws<FsException>(() => fs.Open("/sub", FileOpenMode.Read)).Error);
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal("small.txt", fs.ReadLink("/link"));
        }
    }

    [Theory]
    [InlineData("ext2", 1024)]
    [InlineData("ext3", 2048)]
    [InlineData("ext4", 4096)]
    [InlineData("ext4", 1024)]
    public void Reader_matches_lwext4(string type, int blockSize)
    {
        if (!Tools.NativeAvailable())
        {
            return;
        }

        using var dir = new TempDir();
        var source = BuildSource(dir);
        var image = Tools.CreateExt(dir, type, 64, "-b", blockSize.ToString(), "-d", Tools.ImageArgument(source));
        if (image is null)
        {
            return;
        }

        using var device = new FileBlockDevice(image, writable: false);
        using var reader = ExtReader.Open(device);
        using var native = ExtFileSystem.Open(device, new ExtOpenOptions { ReadOnly = true });
        Assert.Equal(native.Kind, reader.Kind);
        Assert.Equal(native.Label, reader.Label);
        Assert.Equal(native.BlockSize, reader.BlockSize);
        Assert.Equal(native.TotalBytes, reader.TotalBytes);
        Assert.Equal(native.FreeBytes, reader.FreeBytes);
        Assert.Equal(Dump(native, withMetadata: true), Dump(reader, withMetadata: true));
        Assert.Equal(DumpSource(source), Dump(reader, withMetadata: false));
    }

    [Fact]
    public void Journal_of_an_unsafe_removal_is_replayed_in_memory_like_e2fsck_does_on_disk()
    {
        // debugfs writes the journal transaction; the Windows (Cygwin) build of e2fsprogs has no debugfs.
        var debugfs = Tools.Find("debugfs", required: false);
        var e2fsck = Tools.Find("e2fsck", required: false);
        if (OperatingSystem.IsWindows() || debugfs is null || e2fsck is null)
        {
            return;
        }

        using var dir = new TempDir();
        var source = BuildSource(dir);
        var image = Tools.CreateExt(dir, "ext4", 64, "-O", "inline_data,casefold", "-d", source);
        if (image is null)
        {
            return;
        }

        var (code, output) = Tools.Run(debugfs, "-R", "bmap /big.bin 1", image);
        Assert.True(code == 0, output);
        long block = output.Split('\n').Select(l => long.TryParse(l.Trim(), out long b) ? b : 0).First(b => b > 0);

        // A casefolded directory and one committed but unreplayed transaction that rewrites block 1 of big.bin.
        var journalData = dir.File("journal-data");
        File.WriteAllBytes(journalData, Enumerable.Repeat((byte)'J', 4096).ToArray());
        var commands = dir.File("commands");
        File.WriteAllLines(commands,
        [
            "mkdir /cf",
            "set_inode_field /cf flags 0x50000000",
            $"write {Path.Combine(source, "small.txt")} /cf/MixedCase.txt",
            "jo",
            $"jw -b {block} {journalData}",
            "jc",
        ]);
        (code, output) = Tools.Run(debugfs, "-w", "-f", commands, image);
        Assert.True(code == 0, output);
        Assert.True(Probe(image).NeedsRecovery);

        // e2fsck replays the same journal on a copy.
        var recovered = dir.File("recovered.img");
        File.Copy(image, recovered);
        (code, output) = Tools.Run(e2fsck, "-fy", recovered);
        Assert.True(code is 0 or 1, $"e2fsck {code}: {output}");
        Assert.False(Probe(recovered).NeedsRecovery);

        var before = SHA256.HashData(File.ReadAllBytes(image));
        using (var device = new FileBlockDevice(image, writable: false))
        using (var fs = ExtReader.Open(device))
        using (var recoveredDevice = new FileBlockDevice(recovered, writable: false))
        using (var reference = ExtReader.Open(recoveredDevice))
        {
            Assert.True(fs.JournalReplayed);
            Assert.False(fs.JournalPending);
            Assert.Equal(1, fs.ReplayedTransactions);
            Assert.True(fs.Superblock.NeedsRecovery);
            Assert.False(reference.JournalReplayed);
            Assert.Equal(Dump(reference, withMetadata: true), Dump(fs, withMetadata: true));

            var big = File.ReadAllBytes(Path.Combine(source, "big.bin"));
            using var handle = fs.Open("/big.bin", FileOpenMode.Read);
            var data = new byte[big.Length];
            Assert.Equal(big.Length, handle.Read(0, data));
            Assert.Equal(big.AsSpan(0, 4096).ToArray(), data.AsSpan(0, 4096).ToArray());
            Assert.All(data.AsSpan(4096, 4096).ToArray(), b => Assert.Equal((byte)'J', b));
            Assert.Equal(big.AsSpan(8192).ToArray(), data.AsSpan(8192).ToArray());

            // Names in a casefolded directory are found in any case; elsewhere only as written.
            Assert.Equal(6, fs.Stat("/cf/mixedcase.TXT").Size);
            Assert.Equal(6, fs.Stat("/cf/MixedCase.txt").Size);
            Assert.Null(fs.TryStat("/CF/MixedCase.txt"));
            Assert.Null(fs.TryStat("/SMALL.txt"));
        }

        Assert.Equal(before, SHA256.HashData(File.ReadAllBytes(image)));
    }

    // ------------------------------------------------------------------ helpers

    private static ExtSuperblock Probe(string image)
    {
        using var device = new FileBlockDevice(image, writable: false);
        return ExtSuperblock.Parse(device.ReadBytes(1024, 1024))!;
    }

    /// <summary>
    /// Small files (inline with inline_data), a file of 400 KB (indirect blocks with 1 KB blocks), an empty file,
    /// nested folders, a folder of 300 files (an htree), symbolic links (not on Windows).
    /// </summary>
    private static string BuildSource(TempDir dir)
    {
        var root = dir.File("source");
        Directory.CreateDirectory(Path.Combine(root, "sub", "deeper"));
        Directory.CreateDirectory(Path.Combine(root, "many"));
        File.WriteAllText(Path.Combine(root, "small.txt"), "hello\n");
        File.WriteAllText(Path.Combine(root, "inline-max.txt"), new string('i', 100));
        File.WriteAllBytes(Path.Combine(root, "big.bin"), Tools.RandomBytes(400_000, 1));
        File.WriteAllBytes(Path.Combine(root, "empty"), []);
        File.WriteAllText(Path.Combine(root, "sub", "deeper", "f.txt"), "deep");
        File.WriteAllText(Path.Combine(root, "sub", "Юникод имя.txt"), "utf-8");
        for (int i = 0; i < 300; i++)
        {
            File.WriteAllText(Path.Combine(root, "many", $"file_{i:D3}"), i.ToString());
        }

        if (!OperatingSystem.IsWindows())
        {
            File.CreateSymbolicLink(Path.Combine(root, "link"), "small.txt");
            File.CreateSymbolicLink(Path.Combine(root, "long-link"), new string('x', 80) + "/target");
        }

        return root;
    }

    /// <summary>Every path of the source folder with its type, size and content hash (or link target).</summary>
    private static SortedDictionary<string, string> DumpSource(string root)
    {
        var result = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var info in new DirectoryInfo(root).EnumerateFileSystemInfos("*", SearchOption.AllDirectories))
        {
            string path = "/" + Path.GetRelativePath(root, info.FullName).Replace('\\', '/');
            if (info.LinkTarget is { } target)
            {
                result[path] = $"Symlink {Encoding.UTF8.GetByteCount(target)} -> {target}";
            }
            else if (info is DirectoryInfo)
            {
                result[path] = "Directory";
            }
            else
            {
                var data = File.ReadAllBytes(info.FullName);
                result[path] = $"File {data.Length} {Convert.ToHexString(SHA256.HashData(data))}";
            }
        }

        return result;
    }

    /// <summary>Every path of a file system (except lost+found) like <see cref="DumpSource"/>, optionally with metadata.</summary>
    private static SortedDictionary<string, string> Dump(IFileSystem fs, bool withMetadata)
    {
        var result = new SortedDictionary<string, string>(StringComparer.Ordinal);
        var stack = new Stack<string>([FsPath.Root]);
        while (stack.Count > 0)
        {
            foreach (var e in fs.List(stack.Pop()))
            {
                if (e.Path == "/lost+found")
                {
                    continue;
                }

                string text = e.Type switch
                {
                    FsEntryType.Directory => "Directory",
                    FsEntryType.Symlink => $"Symlink {e.Size} -> {fs.ReadLink(e.Path)}",
                    FsEntryType.File => $"File {e.Size} {Convert.ToHexString(SHA256.HashData(ReadFile(fs, e.Path)))}",
                    _ => e.Type.ToString(),
                };
                if (withMetadata)
                {
                    text += $" {e.ModeText} {e.Uid}:{e.Gid} {e.Links} #{e.Inode} m{e.ModifiedUtc:O} a{e.AccessedUtc:O} c{e.ChangedUtc:O}";
                    if (e.IsDirectory)
                    {
                        text += $" size {e.Size}";
                    }
                }

                result[e.Path] = text;
                if (e.IsDirectory)
                {
                    stack.Push(e.Path);
                }
            }
        }

        return result;
    }

    private static byte[] ReadFile(IFileSystem fs, string path)
    {
        using var handle = fs.Open(path, FileOpenMode.Read);
        var data = new byte[handle.Length];
        int done = 0;
        while (done < data.Length)
        {
            // Odd chunk sizes so that reads cross block and run boundaries.
            int n = handle.Read(done, data.AsSpan(done, Math.Min(7777, data.Length - done)));
            Assert.True(n > 0, $"{path}: short read at {done}");
            done += n;
        }

        return data;
    }
}
