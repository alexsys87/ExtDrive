using System.Buffers.Binary;
using ExtDrive.Core.FileSystems;
using ExtDrive.Core.Fsck;
using ExtDrive.Core.IO;
using ExtDrive.Core.Operations;
using ExtDrive.Core.Partitions;
using ExtDrive.Core.Volumes;

namespace ExtDrive.Core.Tests;

public sealed class PartitionTableTests
{
    private static readonly int[] ExpectedNumbers = [1, 2, 5, 6];

    private static void MbrEntry(byte[] sector, int index, byte type, uint start, uint count)
    {
        int e = 446 + (index * 16);
        sector[e + 4] = type;
        BinaryPrimitives.WriteUInt32LittleEndian(sector.AsSpan(e + 8), start);
        BinaryPrimitives.WriteUInt32LittleEndian(sector.AsSpan(e + 12), count);
        sector[510] = 0x55;
        sector[511] = 0xAA;
    }

    [Fact]
    public void Mbr_with_logical_partitions()
    {
        var disk = new byte[64 * 1024 * 1024];
        var mbr = new byte[512];
        MbrEntry(mbr, 0, 0x0C, 2048, 8192);          // FAT32 boot
        MbrEntry(mbr, 1, 0x83, 10240, 20480);        // Linux
        MbrEntry(mbr, 2, 0x05, 40960, 40960);        // extended
        mbr.CopyTo(disk, 0);

        var ebr1 = new byte[512];
        MbrEntry(ebr1, 0, 0x83, 2048, 10000);        // logical 5, relative to this EBR
        MbrEntry(ebr1, 1, 0x05, 20000, 20000);       // next EBR, relative to the extended partition
        ebr1.CopyTo(disk, 40960 * 512);
        var ebr2 = new byte[512];
        MbrEntry(ebr2, 0, 0x82, 2048, 8000);         // logical 6
        ebr2.CopyTo(disk, (40960 + 20000) * 512);

        var parts = PartitionTable.Read(new MemoryBlockDevice(disk, false), out var scheme);
        Assert.Equal(PartitionScheme.Mbr, scheme);
        Assert.Equal(ExpectedNumbers, parts.Select(p => p.Number));
        Assert.Equal(2048L * 512, parts[0].Offset);
        Assert.Equal("FAT32", parts[0].TypeName);
        Assert.Equal("Linux", parts[1].TypeName);
        Assert.Equal((40960L + 2048) * 512, parts[2].Offset);
        Assert.Equal(10000L * 512, parts[2].Length);
        Assert.Equal((40960L + 20000 + 2048) * 512, parts[3].Offset);
        Assert.Equal("Linux swap", parts[3].TypeName);
    }

    [Fact]
    public void Gpt_partitions_and_names()
    {
        var disk = new byte[8 * 1024 * 1024];
        var mbr = new byte[512];
        MbrEntry(mbr, 0, 0xEE, 1, (uint)(disk.Length / 512) - 1);
        mbr.CopyTo(disk, 0);

        var entries = new byte[128 * 128];
        void Entry(int i, Guid type, long first, long last, string name)
        {
            var e = entries.AsSpan(i * 128, 128);
            type.TryWriteBytes(e);
            Guid.NewGuid().TryWriteBytes(e[16..]);
            BinaryPrimitives.WriteInt64LittleEndian(e[32..], first);
            BinaryPrimitives.WriteInt64LittleEndian(e[40..], last);
            System.Text.Encoding.Unicode.GetBytes(name).CopyTo(e[56..]);
        }

        Entry(0, PartitionTypes.EfiSystem, 2048, 4095, "boot");
        Entry(2, PartitionTypes.LinuxData, 4096, 16000, "rootfs");
        entries.CopyTo(disk, 1024);

        var header = new byte[92];
        "EFI PART"u8.CopyTo(header);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(8), 0x00010000);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(12), 92);
        BinaryPrimitives.WriteInt64LittleEndian(header.AsSpan(72), 2);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(80), 128);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(84), 128);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(16), GptCrc32.Compute(header));
        header.CopyTo(disk, 512);

        var parts = PartitionTable.Read(new MemoryBlockDevice(disk, false), out var scheme);
        Assert.Equal(PartitionScheme.Gpt, scheme);
        Assert.Equal(2, parts.Count);
        Assert.Equal("boot", parts[0].Name);
        Assert.Equal("EFI System", parts[0].TypeName);
        Assert.Equal(3, parts[1].Number);
        Assert.Equal("rootfs", parts[1].Name);
        Assert.Equal(4096L * 512, parts[1].Offset);
        Assert.Equal((16000L - 4096 + 1) * 512, parts[1].Length);

        // A broken header CRC hides the table.
        disk[512 + 40] ^= 1;
        Assert.Empty(PartitionTable.Read(new MemoryBlockDevice(disk, false), out _));
    }

    [Fact]
    public void Fat_boot_sector_is_not_taken_for_an_mbr()
    {
        var disk = new byte[4 * 1024 * 1024];
        disk[0] = 0xEB;
        disk[1] = 0x58;
        disk[2] = 0x90;
        "MSDOS5.0"u8.CopyTo(disk.AsSpan(3));
        "FAT32   "u8.CopyTo(disk.AsSpan(82));
        disk[446] = 0x33; // boot code where the table would be
        disk[446 + 4] = 0x12;
        disk[510] = 0x55;
        disk[511] = 0xAA;
        var device = new MemoryBlockDevice(disk, false);
        Assert.Empty(PartitionTable.Read(device, out _));
        Assert.Equal(FsKind.Fat, FsProbe.Probe(device).Kind);
    }
}

public sealed class MiscTests
{
    private static readonly string[] CheckArguments = ["-f", "-n", "-C", "2", "/dev/sdc?offset=4194304"];
    private static readonly string[] JournalArguments = ["-y", "-E", "journal_only", "-C", "2", "/dev/sdc?offset=4194304"];

    [Theory]
    [InlineData("", "/")]
    [InlineData("/", "/")]
    [InlineData("a/b/", "/a/b")]
    [InlineData("\\a\\.\\b\\..\\c", "/a/c")]
    [InlineData("/../x", "/x")]
    public void Paths_are_normalized(string input, string expected) => Assert.Equal(expected, FsPath.Normalize(input));

    [Fact]
    public void Path_helpers()
    {
        Assert.Equal("/a", FsPath.GetParent("/a/b"));
        Assert.Equal("/", FsPath.GetParent("/a"));
        Assert.Equal("b", FsPath.GetName("/a/b"));
        Assert.Equal("/a/b", FsPath.Combine("/a", "b"));
        Assert.Equal("/b", FsPath.Combine("/", "b"));
        Assert.True(FsPath.IsSameOrInside("/a/b/c", "/a/b"));
        Assert.False(FsPath.IsSameOrInside("/a/bc", "/a/b"));
        Assert.False(FsPath.IsValidName("a/b"));
        Assert.False(FsPath.IsValidName(".."));
        Assert.False(FsPath.IsValidName(new string('я', 128)));
        Assert.True(FsPath.IsValidName(new string('я', 127)));
    }

    [Fact]
    public void Mode_text_and_octal()
    {
        Assert.Equal("drwxr-xr-x", FsMode.ToText(FsEntryType.Directory, Convert.ToUInt32("755", 8)));
        Assert.Equal("-rwsr-xr-x", FsMode.ToText(FsEntryType.File, Convert.ToUInt32("4755", 8)));
        Assert.Equal("drwxrwxrwt", FsMode.ToText(FsEntryType.Directory, Convert.ToUInt32("1777", 8)));
        Assert.Equal(Convert.ToUInt32("644", 8), FsMode.ParseOctal("0644"));
        Assert.Null(FsMode.ParseOctal("9"));
        Assert.Equal("0755", FsMode.ToOctal(Convert.ToUInt32("755", 8)));
    }

    [Theory]
    [InlineData(0, "/dev/sda")]
    [InlineData(2, "/dev/sdc")]
    [InlineData(25, "/dev/sdz")]
    [InlineData(26, "/dev/sdaa")]
    [InlineData(27, "/dev/sdab")]
    [InlineData(52, "/dev/sdba")]
    public void Cygwin_disk_names(int number, string expected) => Assert.Equal(expected, E2fsck.CygwinDisk(number));

    [Fact]
    public void E2fsck_arguments()
    {
        var disk = new VolumeSource { DiskNumber = 2, Offset = 4194304 };
        Assert.Equal(CheckArguments, E2fsck.Arguments(disk, FsckMode.CheckOnly, windows: true));
        Assert.Equal(JournalArguments, E2fsck.Arguments(disk, FsckMode.ReplayJournal, windows: true));
        Assert.Equal("/dev/sdc", E2fsck.DeviceArgument(disk with { Offset = 0 }, windows: true));
        if (OperatingSystem.IsWindows())
        {
            Assert.Equal("/cygdrive/c/x/y.img", E2fsck.CygwinPath(@"C:\x\y.img"));
        }
    }

    [Fact]
    public void Windows_names_replace_forbidden_characters()
    {
        Assert.Equal("a_b_c", FileTransfer.WindowsName("a:b*c"));
        Assert.Equal("name", FileTransfer.WindowsName("name. "));
        Assert.Equal("_", FileTransfer.WindowsName("..."));
    }

    [Fact]
    public void Fsck_progress_is_spread_over_five_passes()
    {
        Assert.Equal(0.0, new FsckProgress(1, 0, 100).Overall, 3);
        Assert.Equal(0.5, new FsckProgress(3, 50, 100).Overall, 3);
        Assert.Equal(1.0, new FsckProgress(5, 100, 100).Overall, 3);
    }
}

public sealed class FileTransferTests
{
    [Fact]
    public void Import_export_and_copy_roundtrip()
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

        var src = Path.Combine(dir.Path, "src");
        Directory.CreateDirectory(Path.Combine(src, "sub", "deeper"));
        File.WriteAllBytes(Path.Combine(src, "a.bin"), Tools.RandomBytes(2_500_000, 1));
        File.WriteAllText(Path.Combine(src, "sub", "b.txt"), "привет");
        File.WriteAllBytes(Path.Combine(src, "sub", "deeper", "empty"), []);

        using var fs = Ext.ExtFileSystem.Open(new FileBlockDevice(image, true), new Ext.ExtOpenOptions { OwnsDevice = true });
        fs.CreateDirectory("/target");

        var progress = new List<TransferProgress>();
        var import = new FileTransfer(progress: new SyncProgress<TransferProgress>(progress.Add));
        import.Import(fs, [src], "/target");
        Assert.Empty(import.Report.Errors);
        Assert.Equal(3, import.Report.Files);
        Assert.Equal(3, import.Report.Directories);
        Assert.Equal(1.0, progress[^1].Fraction, 3);

        // second import: conflicts are skipped by default
        var again = new FileTransfer();
        again.Import(fs, [Path.Combine(src, "a.bin")], "/target/src");
        Assert.Single(again.Report.Skipped);

        // copy inside the file system, into the same directory → "a (2).bin"
        var copy = new FileTransfer();
        copy.Copy(fs, ["/target/src/a.bin"], fs, "/target/src");
        Assert.NotNull(fs.TryStat("/target/src/a (2).bin"));
        Assert.Throws<FsException>(() => new FileTransfer().Copy(fs, ["/target/src"], fs, "/target/src/sub"));

        var outDir = Path.Combine(dir.Path, "out");
        var export = new FileTransfer();
        export.Export(fs, ["/target/src"], outDir);
        Assert.Empty(export.Report.Errors);
        Assert.Equal(File.ReadAllBytes(Path.Combine(src, "a.bin")), File.ReadAllBytes(Path.Combine(outDir, "src", "a.bin")));
        Assert.Equal(File.ReadAllBytes(Path.Combine(src, "a.bin")), File.ReadAllBytes(Path.Combine(outDir, "src", "a (2).bin")));
        Assert.Equal("привет", File.ReadAllText(Path.Combine(outDir, "src", "sub", "b.txt")));
        Assert.True(File.Exists(Path.Combine(outDir, "src", "sub", "deeper", "empty")));

        var delete = new FileTransfer();
        delete.Delete(fs, ["/target/src"]);
        Assert.Null(fs.TryStat("/target/src"));
    }

    private sealed class SyncProgress<T>(Action<T> action) : IProgress<T>
    {
        public void Report(T value) => action(value);
    }
}
