using System.Buffers.Binary;
using ExtDrive.Core.Ext;
using ExtDrive.Core.FileSystems;
using ExtDrive.Core.Fsck;
using ExtDrive.Core.IO;
using ExtDrive.Core.Volumes;

namespace ExtDrive.Core.Tests;

public sealed class ExtFileSystemTests
{
    private static readonly string[] ExpectedNames = ["big.bin", "sub"];

    private static ExtFileSystem OpenImage(string image, bool readOnly = false) =>
        ExtFileSystem.Open(new FileBlockDevice(image, writable: !readOnly), new ExtOpenOptions { ReadOnly = readOnly, OwnsDevice = true });

    private static async Task AssertCleanAsync(string image)
    {
        var e2fsck = Tools.Find("e2fsck");
        if (e2fsck is null)
        {
            return;
        }

        var result = await E2fsck.RunAsync(new VolumeSource { ImagePath = image }, FsckMode.CheckOnly, executable: e2fsck);
        Assert.True(result.IsClean, $"e2fsck exit {result.ExitCode}:\n{result.Output}");
    }

    private static byte[] ReadAll(IFileSystem fs, string path)
    {
        using var h = fs.Open(path, FileOpenMode.Read);
        var data = new byte[h.Length];
        int n = h.Read(0, data);
        Assert.Equal(data.Length, n);
        return data;
    }

    [Theory]
    [InlineData("ext4", "")]
    [InlineData("ext4", "-b 1024")]
    [InlineData("ext4", "-O ^64bit,^metadata_csum")]
    [InlineData("ext4", "-O metadata_csum_seed")]
    [InlineData("ext3", "")]
    [InlineData("ext2", "")]
    public async Task Write_read_rename_delete_and_fsck_is_clean(string type, string options)
    {
        var extra = options.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (!Tools.NativeAvailable())
        {
            return;
        }

        using var dir = new TempDir();
        var image = Tools.CreateExt(dir, type, 64, extra);
        if (image is null)
        {
            return;
        }

        var big = Tools.RandomBytes(3 * 1024 * 1024 + 123, 1);
        var small = Tools.RandomBytes(5000, 2);
        using (var fs = OpenImage(image))
        {
            Assert.False(fs.IsReadOnly);
            Assert.Equal("testvol", fs.Label);
            Assert.Equal(type == "ext4" ? FsKind.Ext4 : type == "ext3" ? FsKind.Ext3 : FsKind.Ext2, fs.Kind);
            Assert.Equal(type != "ext2", fs.JournalActive);

            fs.CreateDirectory("/dir");
            fs.CreateDirectory("/dir/sub");
            Assert.Throws<FsException>(() => fs.CreateDirectory("/dir"));
            using (var h = fs.Open("/dir/big.bin", FileOpenMode.CreateNew))
            {
                h.Write(0, big.AsSpan(0, 1000));
                h.Write(1000, big.AsSpan(1000));
            }

            using (var h = fs.Open("/dir/sub/Имя файла.txt", FileOpenMode.CreateOrTruncate))
            {
                h.Write(0, small);
            }

            Assert.Equal(big, ReadAll(fs, "/dir/big.bin"));
            Assert.Equal(small, ReadAll(fs, "/dir/sub/Имя файла.txt"));

            var names = fs.List("/dir").Select(e => e.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray();
            Assert.Equal(ExpectedNames, names);
            var entry = fs.Stat("/dir/big.bin");
            Assert.Equal(big.Length, entry.Size);
            Assert.Equal(FsEntryType.File, entry.Type);
            Assert.True(entry.ModifiedUtc > DateTime.UtcNow.AddMinutes(-10));

            // sparse write past the end, then truncate
            using (var h = fs.Open("/dir/sub/Имя файла.txt", FileOpenMode.ReadWrite))
            {
                h.Write(100_000, [1, 2, 3]);
                Assert.Equal(100_003, h.Length);
                h.SetLength(10);
            }

            Assert.Equal(small.AsSpan(0, 10).ToArray(), ReadAll(fs, "/dir/sub/Имя файла.txt"));

            fs.SetMode("/dir/big.bin", Convert.ToUInt32("600", 8));
            fs.SetOwner("/dir/big.bin", 1000, 1000);
            var changed = fs.Stat("/dir/big.bin");
            Assert.Equal(Convert.ToUInt32("600", 8), changed.Mode);
            Assert.Equal(1000u, changed.Uid);

            fs.CreateSymlink("/link", "dir/big.bin");
            Assert.Equal("dir/big.bin", fs.ReadLink("/link"));
            Assert.Equal(FsEntryType.Symlink, fs.Stat("/link").Type);

            fs.Rename("/dir/big.bin", "/big-moved.bin");
            Assert.Null(fs.TryStat("/dir/big.bin"));
            Assert.Equal(big, ReadAll(fs, "/big-moved.bin"));
            Assert.Throws<FsException>(() => fs.Rename("/dir", "/dir/sub/inside"));

            var notEmpty = Assert.Throws<FsException>(() => fs.DeleteDirectory("/dir", recursive: false));
            Assert.Equal(FsError.NotEmpty, notEmpty.Error);
            fs.DeleteFile("/link");
            fs.DeleteDirectory("/dir", recursive: true);
            Assert.Null(fs.TryStat("/dir"));
        }

        await AssertCleanAsync(image);

        using (var fs = OpenImage(image, readOnly: true))
        {
            Assert.True(fs.IsReadOnly);
            Assert.Equal(big, ReadAll(fs, "/big-moved.bin"));
            Assert.Throws<FsException>(() => fs.CreateDirectory("/nope"));
        }
    }

    [Fact]
    public async Task Many_files_in_one_directory_use_the_htree_correctly()
    {
        if (!Tools.NativeAvailable())
        {
            return;
        }

        using var dir = new TempDir();
        var image = Tools.CreateExt(dir, "ext4", 64);
        if (image is null)
        {
            return;
        }

        using (var fs = OpenImage(image))
        {
            fs.CreateDirectory("/many");
            for (int i = 0; i < 1500; i++)
            {
                using var h = fs.Open($"/many/file-with-a-rather-long-name-{i:D5}.txt", FileOpenMode.CreateNew);
                h.Write(0, BitConverter.GetBytes(i));
            }

            Assert.Equal(1500, fs.List("/many").Count);
            for (int i = 0; i < 1500; i += 3)
            {
                fs.DeleteFile($"/many/file-with-a-rather-long-name-{i:D5}.txt");
            }

            Assert.Equal(1000, fs.List("/many").Count);
        }

        await AssertCleanAsync(image);
    }

    [Fact]
    public async Task E2fsck_finds_and_repairs_a_damaged_bitmap()
    {
        if (!Tools.NativeAvailable())
        {
            return;
        }

        using var dir = new TempDir();
        var image = Tools.CreateExt(dir, "ext4", 32);
        var e2fsck = Tools.Find("e2fsck");
        if (image is null || e2fsck is null)
        {
            return;
        }

        using (var fs = OpenImage(image))
        {
            for (int i = 0; i < 20; i++)
            {
                using var h = fs.Open($"/f{i}", FileOpenMode.CreateNew);
                h.Write(0, Tools.RandomBytes(10000, i));
            }
        }

        // Zero the block bitmap of group 0 (group descriptors start in the block after the superblock).
        using (var f = new FileStream(image, FileMode.Open, FileAccess.ReadWrite))
        {
            var sb = new byte[1024];
            f.Position = 1024;
            f.ReadExactly(sb);
            int blockSize = 1024 << BinaryPrimitives.ReadInt32LittleEndian(sb.AsSpan(24));
            long gdt = (blockSize == 1024 ? 2 : 1) * (long)blockSize;
            var gd = new byte[32];
            f.Position = gdt;
            f.ReadExactly(gd);
            long bitmap = BinaryPrimitives.ReadUInt32LittleEndian(gd) * (long)blockSize;
            f.Position = bitmap;
            f.Write(new byte[blockSize]);
        }

        var source = new VolumeSource { ImagePath = image };
        var check = await E2fsck.RunAsync(source, FsckMode.CheckOnly, executable: e2fsck);
        Assert.True(check.Uncorrected, $"expected errors, exit {check.ExitCode}:\n{check.Output}");

        var repair = await E2fsck.RunAsync(source, FsckMode.Repair, executable: e2fsck);
        Assert.True(repair.Corrected && !repair.Failed, $"exit {repair.ExitCode}:\n{repair.Output}");

        await AssertCleanAsync(image);
        using var reopened = OpenImage(image, readOnly: true);
        Assert.Equal(20, reopened.List("/").Count(e => e.Name.StartsWith('f')));
    }

    [Fact]
    public void Probe_reads_the_superblock()
    {
        using var dir = new TempDir();
        var image = Tools.CreateExt(dir, "ext4", 16);
        if (image is null)
        {
            return;
        }

        using var device = new FileBlockDevice(image, writable: false);
        var probe = FsProbe.Probe(device);
        Assert.Equal(FsKind.Ext4, probe.Kind);
        Assert.Equal("testvol", probe.Label);
        Assert.NotNull(probe.Ext);
        Assert.True(probe.Ext!.HasJournal);
        Assert.True(probe.Ext.IsClean);
        Assert.False(probe.Ext.NeedsRecovery);
        Assert.Contains("extent", probe.Ext.FeatureNames);
        Assert.True(probe.Ext.CanOpen);
        Assert.Equal(16L * 1024 * 1024, probe.Size);
    }

    [Fact]
    public async Task Partitioned_image_is_scanned_and_opened_at_its_offset()
    {
        if (!Tools.NativeAvailable())
        {
            return;
        }

        using var dir = new TempDir();
        var fsImage = Tools.CreateExt(dir, "ext4", 24);
        if (fsImage is null)
        {
            return;
        }

        // 1 MiB gap with an MBR, then the file system.
        var disk = dir.File("disk.img");
        long start = 2048 * 512;
        var fsBytes = File.ReadAllBytes(fsImage);
        using (var f = File.Create(disk))
        {
            var mbr = new byte[512];
            mbr[446 + 4] = 0x83;
            BinaryPrimitives.WriteUInt32LittleEndian(mbr.AsSpan(446 + 8), 2048);
            BinaryPrimitives.WriteUInt32LittleEndian(mbr.AsSpan(446 + 12), (uint)(fsBytes.Length / 512));
            mbr[510] = 0x55;
            mbr[511] = 0xAA;
            f.Write(mbr);
            f.Position = start;
            f.Write(fsBytes);
        }

        var scanned = DeviceScanner.ScanImage(disk);
        var part = Assert.Single(scanned.Partitions);
        Assert.Equal(start, part.Source.Offset);
        Assert.Equal(1, part.Source.PartitionNumber);
        Assert.Equal(FsKind.Ext4, part.Probe.Kind);

        using (var volume = OpenedVolume.Open(part.Source, new VolumeOpenOptions()))
        {
            using var h = volume.FileSystem.Open("/hello.txt", FileOpenMode.CreateNew);
            h.Write(0, "hello"u8);
        }

        using (var volume = OpenedVolume.Open(part.Source, new VolumeOpenOptions { ReadOnly = true }))
        {
            Assert.Equal("hello"u8.ToArray(), ReadAll(volume.FileSystem, "/hello.txt"));
        }

        // e2fsck with the "offset" io option checks the partition inside the disk image.
        var e2fsck = Tools.Find("e2fsck");
        if (e2fsck is not null)
        {
            var result = await E2fsck.RunAsync(part.Source, FsckMode.CheckOnly, executable: e2fsck);
            Assert.True(result.IsClean, $"exit {result.ExitCode}:\n{result.Output}");
        }
    }
}
