using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using ExtDrive.Core.FileSystems;
using ExtDrive.Core.IO;
using ExtDrive.Core.Partitions;
using ExtDrive.Core.SquashFs;
using ExtDrive.Core.Volumes;

namespace ExtDrive.Core.Tests;

/// <summary>
/// Writing an edited SquashFS back: in place, growing the partition (MBR and GPT) into free space, refusing when
/// there is no room, keeping an OpenWrt overlay in the same partition, and whole image files.
/// </summary>
public sealed class SquashFsApplyTests
{
    private const long MiB = 1 << 20;

    private static readonly Guid LinuxData = PartitionTypes.LinuxData;

    /// <summary>A small SquashFS image (gzip, 64 KiB blocks) made by the writer.</summary>
    private static byte[] MakeImage(int payload = 100_000)
    {
        var root = new SquashTreeNode(string.Empty, new SquashTreeInode { Type = FsEntryType.Directory, Mode = Convert.ToUInt32("755", 8) });
        var etc = root.Add(new SquashTreeNode("etc", new SquashTreeInode { Type = FsEntryType.Directory, Mode = Convert.ToUInt32("755", 8) }));
        var hostname = Encoding.UTF8.GetBytes("router\n");
        etc.Add(new SquashTreeNode("hostname", new SquashTreeInode { Type = FsEntryType.File, Mode = Convert.ToUInt32("644", 8), Size = hostname.Length, OpenData = () => new MemoryStream(hostname) }));
        var data = Tools.RandomBytes(payload, 5);
        root.Add(new SquashTreeNode("data.bin", new SquashTreeInode { Type = FsEntryType.File, Mode = Convert.ToUInt32("644", 8), Size = data.Length, OpenData = () => new MemoryStream(data) }));
        using var ms = new MemoryStream();
        SquashFsWriter.Write(root, ms, new SquashFsSettings { Compressor = SquashFsCompressor.Gzip, BlockSize = 65536 });
        return ms.ToArray();
    }

    private static void WriteAt(string path, long offset, ReadOnlySpan<byte> data)
    {
        using var f = new FileStream(path, FileMode.Open, FileAccess.Write);
        f.Position = offset;
        f.Write(data);
    }

    private static string CreateDisk(TempDir dir, long size)
    {
        var path = dir.File($"disk-{Guid.NewGuid():N}.img");
        using var f = File.Create(path);
        f.SetLength(size);
        return path;
    }

    private static void WriteMbr(string path, params (long Start, long Length, byte Type)[] parts)
    {
        var mbr = new byte[512];
        for (int i = 0; i < parts.Length; i++)
        {
            int e = 446 + (i * 16);
            mbr[e + 4] = parts[i].Type;
            BinaryPrimitives.WriteUInt32LittleEndian(mbr.AsSpan(e + 8), (uint)(parts[i].Start / 512));
            BinaryPrimitives.WriteUInt32LittleEndian(mbr.AsSpan(e + 12), (uint)(parts[i].Length / 512));
        }

        mbr[510] = 0x55;
        mbr[511] = 0xAA;
        WriteAt(path, 0, mbr);
    }

    private static void WriteGpt(string path, long diskSize, params (long Start, long Length)[] parts)
    {
        const int Lba = 512;
        long lbas = diskSize / Lba;
        var table = new byte[128 * 128];
        for (int i = 0; i < parts.Length; i++)
        {
            var e = table.AsSpan(i * 128, 128);
            LinuxData.TryWriteBytes(e);
            Guid.NewGuid().TryWriteBytes(e[16..]);
            BinaryPrimitives.WriteUInt64LittleEndian(e[32..], (ulong)(parts[i].Start / Lba));
            BinaryPrimitives.WriteUInt64LittleEndian(e[40..], (ulong)(((parts[i].Start + parts[i].Length) / Lba) - 1));
            Encoding.Unicode.GetBytes($"part{i + 1}").CopyTo(e[56..]);
        }

        uint tableCrc = GptCrc32.Compute(table);
        byte[] Header(long current, long backup, long entries)
        {
            var h = new byte[Lba];
            Encoding.ASCII.GetBytes("EFI PART").CopyTo(h, 0);
            BinaryPrimitives.WriteUInt32LittleEndian(h.AsSpan(8), 0x00010000);
            BinaryPrimitives.WriteUInt32LittleEndian(h.AsSpan(12), 92);
            BinaryPrimitives.WriteUInt64LittleEndian(h.AsSpan(24), (ulong)current);
            BinaryPrimitives.WriteUInt64LittleEndian(h.AsSpan(32), (ulong)backup);
            BinaryPrimitives.WriteUInt64LittleEndian(h.AsSpan(40), 34);
            BinaryPrimitives.WriteUInt64LittleEndian(h.AsSpan(48), (ulong)(lbas - 34));
            Guid.NewGuid().TryWriteBytes(h.AsSpan(56));
            BinaryPrimitives.WriteUInt64LittleEndian(h.AsSpan(72), (ulong)entries);
            BinaryPrimitives.WriteUInt32LittleEndian(h.AsSpan(80), 128);
            BinaryPrimitives.WriteUInt32LittleEndian(h.AsSpan(84), 128);
            BinaryPrimitives.WriteUInt32LittleEndian(h.AsSpan(88), tableCrc);
            BinaryPrimitives.WriteUInt32LittleEndian(h.AsSpan(16), GptCrc32.Compute(h.AsSpan(0, 92)));
            return h;
        }

        WriteMbr(path, (512, Math.Min(diskSize - 512, uint.MaxValue * 512L), 0xEE));
        WriteAt(path, Lba, Header(1, lbas - 1, 2));
        WriteAt(path, 2 * Lba, table);
        WriteAt(path, (lbas - 33) * Lba, table);
        WriteAt(path, (lbas - 1) * Lba, Header(lbas - 1, 1, lbas - 33));
    }

    /// <summary>Both GPT headers and tables are valid and agree; returns the entries.</summary>
    private static (long First, long Last)[] CheckGpt(string path)
    {
        var disk = File.ReadAllBytes(path);
        (long, long)[]? result = null;
        foreach (long lba in new[] { 1L, (disk.Length / 512) - 1 })
        {
            var h = disk.AsSpan((int)(lba * 512), 512).ToArray();
            Assert.Equal("EFI PART", Encoding.ASCII.GetString(h, 0, 8));
            uint crc = BinaryPrimitives.ReadUInt32LittleEndian(h.AsSpan(16));
            h.AsSpan(16, 4).Clear();
            Assert.Equal(crc, GptCrc32.Compute(h.AsSpan(0, 92)));
            long entries = (long)BinaryPrimitives.ReadUInt64LittleEndian(h.AsSpan(72));
            var table = disk.AsSpan((int)(entries * 512), 128 * 128);
            Assert.Equal(BinaryPrimitives.ReadUInt32LittleEndian(h.AsSpan(88)), GptCrc32.Compute(table));
            var parts = new List<(long, long)>();
            for (int i = 0; i < 128; i++)
            {
                var e = table.Slice(i * 128, 128);
                if (new Guid(e[..16]) != Guid.Empty)
                {
                    parts.Add(((long)BinaryPrimitives.ReadUInt64LittleEndian(e[32..]), (long)BinaryPrimitives.ReadUInt64LittleEndian(e[40..])));
                }
            }

            if (result is null)
            {
                result = [.. parts];
            }
            else
            {
                Assert.Equal(result, parts);
            }
        }

        return result!;
    }

    private static VolumeSource PartitionSource(string disk, int number)
    {
        using var device = new FileBlockDevice(disk, writable: false);
        var entry = PartitionTable.Read(device, out _).Single(e => e.Number == number);
        return new VolumeSource { ImagePath = disk, Offset = entry.Offset, Length = entry.Length, PartitionNumber = number };
    }

    private static SquashFsApplyResult Edit(TempDir dir, VolumeSource source, Action<SquashFsEditor> edit)
    {
        using var volume = OpenedVolume.Open(source, new VolumeOpenOptions { ReadOnly = true });
        var lower = (SquashFsFileSystem)volume.FileSystem;
        var target = SquashFsApply.Analyze(source, lower.BytesUsed);
        using var editor = new SquashFsEditor(lower, target.MaxLength);
        edit(editor);
        return SquashFsApply.Apply(editor, source, new SquashFsApplyOptions { BackupDirectory = Path.Combine(dir.Path, "backup"), WorkDirectory = dir.Path });
    }

    private static void AddFile(SquashFsEditor editor, string path, byte[] data)
    {
        using var h = editor.Open(path, FileOpenMode.CreateNew);
        h.Write(0, data);
    }

    private static byte[] ReadFile(VolumeSource source, string path)
    {
        using var volume = OpenedVolume.Open(source, new VolumeOpenOptions { ReadOnly = true });
        using var h = volume.FileSystem.Open(path, FileOpenMode.Read);
        var data = new byte[h.Length];
        h.Read(0, data);
        return data;
    }

    [Fact]
    public void Image_that_fits_is_written_in_place_and_the_old_one_is_backed_up()
    {
        using var dir = new TempDir();
        var image = MakeImage();
        var disk = CreateDisk(dir, 16 * MiB);
        WriteMbr(disk, (1 * MiB, 8 * MiB, 0x83), (9 * MiB, 4 * MiB, 0x83));
        WriteAt(disk, 1 * MiB, image);
        var source = PartitionSource(disk, 1);
        byte[] second = File.ReadAllBytes(disk).AsSpan((int)(9 * MiB), (int)(4 * MiB)).ToArray();

        var added = Tools.RandomBytes(200_000, 11);
        var result = Edit(dir, source, e =>
        {
            AddFile(e, "/etc/new.bin", added);
            e.DeleteFile("/data.bin");
        });

        Assert.Null(result.PartitionNewLength);
        Assert.Equal(added, ReadFile(source, "/etc/new.bin"));
        Assert.Equal("router\n", Encoding.UTF8.GetString(ReadFile(source, "/etc/hostname")));
        Assert.Equal(source, PartitionSource(disk, 1));
        Assert.Equal(second, File.ReadAllBytes(disk).AsSpan((int)(9 * MiB), (int)(4 * MiB)).ToArray());

        // The backup is the old image.
        var backup = File.ReadAllBytes(result.BackupPath!);
        Assert.Equal(image, backup);
    }

    [Fact]
    public void Mbr_partition_grows_into_free_space_after_it()
    {
        using var dir = new TempDir();
        var image = MakeImage();
        long partLength = (image.Length + 511) / 512 * 512;
        var disk = CreateDisk(dir, 32 * MiB);
        WriteMbr(disk, (1 * MiB, partLength, 0x83), (20 * MiB, 4 * MiB, 0x83));
        WriteAt(disk, 1 * MiB, image);
        var source = PartitionSource(disk, 1);
        var target = SquashFsApply.Analyze(source, image.Length);
        Assert.Equal(19 * MiB, target.MaxLength);
        Assert.Null(target.OverlayOffset);

        var added = Tools.RandomBytes((int)(3 * MiB), 12);
        var result = Edit(dir, source, e => AddFile(e, "/big.bin", added));

        Assert.Equal(partLength, result.PartitionOldLength);
        Assert.Equal(result.WrittenBytes, result.PartitionNewLength);
        var grown = PartitionSource(disk, 1);
        Assert.Equal(1 * MiB, grown.Offset);
        Assert.Equal(result.WrittenBytes, grown.Length);
        Assert.Equal(20 * MiB, PartitionSource(disk, 2).Offset);
        Assert.Equal(added, ReadFile(grown, "/big.bin"));
        Assert.Equal(image, File.ReadAllBytes(result.BackupPath!));
    }

    [Fact]
    public void Gpt_partition_grows_with_both_tables_updated()
    {
        using var dir = new TempDir();
        var image = MakeImage();
        long partLength = (image.Length + 4095) / 4096 * 4096;
        var disk = CreateDisk(dir, 32 * MiB);
        WriteGpt(disk, 32 * MiB, (1 * MiB, partLength), (20 * MiB, 4 * MiB));
        WriteAt(disk, 1 * MiB, image);
        var source = PartitionSource(disk, 1);

        var added = Tools.RandomBytes((int)(2 * MiB), 13);
        var result = Edit(dir, source, e => AddFile(e, "/big.bin", added));

        var parts = CheckGpt(disk);
        Assert.Equal((1 * MiB) / 512, parts[0].First);
        Assert.Equal(((1 * MiB) + result.WrittenBytes) / 512 - 1, parts[0].Last);
        Assert.Equal((20 * MiB) / 512, parts[1].First);
        Assert.Equal(added, ReadFile(PartitionSource(disk, 1), "/big.bin"));
    }

    [Fact]
    public void No_room_after_the_partition_is_refused_without_writing()
    {
        using var dir = new TempDir();
        var image = MakeImage();
        long partLength = (image.Length + 511) / 512 * 512;
        var disk = CreateDisk(dir, 16 * MiB);
        WriteMbr(disk, (1 * MiB, partLength, 0x83), ((1 * MiB) + partLength, 4 * MiB, 0x83));
        WriteAt(disk, 1 * MiB, image);
        var before = SHA256.HashData(File.ReadAllBytes(disk));

        var ex = Assert.Throws<FsException>(() => Edit(dir, PartitionSource(disk, 1), e => AddFile(e, "/big.bin", Tools.RandomBytes((int)MiB, 14))));
        Assert.Equal(FsError.NoSpace, ex.Error);
        Assert.Equal(before, SHA256.HashData(File.ReadAllBytes(disk)));
        Assert.False(Directory.Exists(Path.Combine(dir.Path, "backup")) && Directory.GetFiles(Path.Combine(dir.Path, "backup")).Length > 0);
    }

    [Fact]
    public void OpenWrt_overlay_in_the_partition_keeps_its_offset()
    {
        using var dir = new TempDir();
        var image = MakeImage(payload: 400_000);
        long overlay = (image.Length + 65535) / 65536 * 65536;
        var disk = CreateDisk(dir, 16 * MiB);
        WriteMbr(disk, (1 * MiB, 12 * MiB, 0x83));
        WriteAt(disk, 1 * MiB, image);

        // ext4 superblock of the overlay: magic plus a marker to check it is untouched.
        var sb = new byte[1024];
        BinaryPrimitives.WriteUInt16LittleEndian(sb.AsSpan(56), 0xEF53);
        Encoding.ASCII.GetBytes("overlay-marker").CopyTo(sb, 120);
        WriteAt(disk, (1 * MiB) + overlay + 1024, sb);
        var source = PartitionSource(disk, 1);
        var target = SquashFsApply.Analyze(source, image.Length);
        Assert.Equal(overlay, target.OverlayOffset);
        Assert.Equal("ext4", target.OverlayKind);
        Assert.Equal(overlay, target.MaxLength);

        // Smaller image: bytes_used is padded to the overlay offset.
        var result = Edit(dir, source, e =>
        {
            e.DeleteFile("/data.bin");
            AddFile(e, "/etc/small", Encoding.UTF8.GetBytes("x"));
        });
        Assert.Equal(overlay, result.NewBytesUsed);
        Assert.Equal("x", Encoding.UTF8.GetString(ReadFile(source, "/etc/small")));
        var after = File.ReadAllBytes(disk).AsSpan((int)((1 * MiB) + overlay + 1024), 1024).ToArray();
        Assert.Equal(sb, after);
        Assert.Equal(overlay, SquashFsApply.Analyze(source, result.NewBytesUsed).OverlayOffset);

        var unsquashfs = Tools.Find("unsquashfs", required: OperatingSystem.IsLinux());
        if (unsquashfs is not null)
        {
            var copy = dir.File("part.sqfs");
            File.WriteAllBytes(copy, File.ReadAllBytes(disk).AsSpan((int)MiB, (int)overlay).ToArray());
            var (code, output) = Tools.Run(unsquashfs, "-d", Path.Combine(dir.Path, "x"), "-no-xattrs", copy);
            Assert.True(code == 0, output);
            Assert.Equal("x", File.ReadAllText(Path.Combine(dir.Path, "x", "etc", "small")));
        }

        // Larger than the room before the overlay: refused (moving the overlay is not supported).
        var ex = Assert.Throws<FsException>(() => Edit(dir, source, e => AddFile(e, "/big.bin", Tools.RandomBytes((int)overlay, 15))));
        Assert.Equal(FsError.NoSpace, ex.Error);
        Assert.Equal(sb, File.ReadAllBytes(disk).AsSpan((int)((1 * MiB) + overlay + 1024), 1024).ToArray());
    }

    [Fact]
    public void Whole_image_file_grows_and_shrinks()
    {
        using var dir = new TempDir();
        var path = dir.File("root.sqfs");
        File.WriteAllBytes(path, MakeImage());
        var source = new VolumeSource { ImagePath = path, Offset = 0, Length = new FileInfo(path).Length };
        Assert.True(SquashFsApply.Analyze(source, source.Length).IsWholeFile);

        var big = Tools.RandomBytes((int)(2 * MiB), 16);
        var grown = Edit(dir, source, e => AddFile(e, "/big.bin", big));
        Assert.Equal(grown.WrittenBytes, new FileInfo(path).Length);
        source = source with { Length = new FileInfo(path).Length };
        Assert.Equal(big, ReadFile(source, "/big.bin"));

        var shrunk = Edit(dir, source, e => e.DeleteFile("/big.bin"));
        Assert.True(shrunk.WrittenBytes < grown.WrittenBytes);
        Assert.Equal(shrunk.WrittenBytes, new FileInfo(path).Length);
        source = source with { Length = new FileInfo(path).Length };
        using var volume = OpenedVolume.Open(source, new VolumeOpenOptions { ReadOnly = true });
        Assert.Null(volume.FileSystem.TryStat("/big.bin"));
    }
}
