using System.IO;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using ExtDrive.Core.FileSystems;
using ExtDrive.Core.Fsck;
using ExtDrive.Core.IO;
using ExtDrive.Core.Volumes;
using ExtDrive.Core.Windows;

namespace ExtDrive.App.Services;

/// <summary>
/// "--disk-test &lt;ext image&gt;": the physical-disk path on a virtual disk (VHD attached by CI with diskpart, one
/// MBR partition without a file system). Finds the disk, writes the ext image into the partition through
/// \\.\PhysicalDriveN with the Windows volume locked, opens it like a card, writes files, lets e2fsck check and
/// repair it through /dev/sdX?offset=…, and reads the files back. Writes %LOCALAPPDATA%\ExtDrive\disk-test.log;
/// the exit code is the result (0 = passed).
/// </summary>
[SupportedOSPlatform("windows")]
public static class DiskTest
{
    public const string Argument = "--disk-test";

    public static string LogPath => Path.Combine(SettingsService.DataFolder, "disk-test.log");

    public static async Task<int> RunAsync(string image)
    {
        var log = new List<string>();
        void Step(string text) => log.Add($"{DateTime.Now:HH:mm:ss.fff} {text}");
        try
        {
            var disks = WindowsDisks.Enumerate();
            foreach (var d in disks)
            {
                Step($"disk {d.Number}: {d.Model} {d.Size} bytes, bus {d.BusType}, sector {d.SectorSize}, external {d.IsExternal}, system {d.IsSystem}");
            }

            var disk = disks.Where(d => !d.IsSystem && d.BusType is StorageBusType.Virtual or StorageBusType.FileBackedVirtual).ToList() is { Count: > 0 } virtualDisks
                ? virtualDisks[^1]
                : throw new InvalidOperationException("No virtual disk attached");
            var scanned = DeviceScanner.ScanDisks(includeInternal: true).Single(s => s.Disk?.Number == disk.Number);
            Step($"scanned {scanned.Title}: {scanned.Scheme}, {scanned.Partitions.Count} partition(s) {scanned.Error}");
            var partition = scanned.Partitions[0];
            var source = partition.Source;
            Step($"partition {source.PartitionNumber} at {source.Offset}, {source.Length} bytes, now {partition.Probe.KindName}");

            byte[] fsImage = await File.ReadAllBytesAsync(image);
            Assert(fsImage.Length <= source.Length, "the image fits into the partition");
            using (var lck = WindowsDisks.LockVolumes(disk.Number, source.Offset, source.Length))
            {
                Step($"locked {lck.Locked.Count} volume(s), failed {lck.Failed.Count}");
                Assert(lck.Failed.Count == 0, "volume lock");
                using var device = WindowsDisks.OpenDisk(disk, writable: true);
                for (int pos = 0; pos < fsImage.Length; pos += 1 << 20)
                {
                    int n = Math.Min(1 << 20, fsImage.Length - pos);
                    device.Write(source.Offset + pos, fsImage.AsSpan(pos, n));
                }

                // An unaligned write and read through the bounce buffer must round-trip too.
                var odd = RandomNumberGenerator.GetBytes(1000);
                long oddOffset = source.Offset + fsImage.Length + 777;
                if (oddOffset + odd.Length < source.Offset + source.Length)
                {
                    device.Write(oddOffset, odd);
                    var back = new byte[odd.Length];
                    device.Read(oddOffset, back);
                    Assert(back.AsSpan().SequenceEqual(odd), "unaligned raw write/read");
                }

                device.Flush();
            }

            Step("image written to the partition");

            var probe = DeviceScanner.ScanDisks(includeInternal: true).Single(s => s.Disk?.Number == disk.Number).Partitions[0];
            Step($"probe after writing: {probe.Probe.KindName} '{probe.Probe.Label}'");
            Assert(probe.Probe.IsExt, "ext found on the partition");

            var data = RandomNumberGenerator.GetBytes(3 * 1024 * 1024 + 5);
            using (var volume = OpenedVolume.Open(source, new VolumeOpenOptions()))
            {
                var fs = volume.FileSystem;
                Assert(!fs.IsReadOnly, "opened read-write");
                fs.CreateDirectory("/card");
                using (var h = fs.Open("/card/data.bin", FileOpenMode.CreateNew))
                {
                    h.Write(0, data);
                }

                for (int i = 0; i < 50; i++)
                {
                    using var h = fs.Open($"/card/f{i}", FileOpenMode.CreateNew);
                    h.Write(0, BitConverter.GetBytes(i));
                }

                fs.DeleteFile("/card/f7");
                Step("files written through \\\\.\\PhysicalDrive" + disk.Number);
            }

            foreach (var mode in new[] { FsckMode.CheckOnly, FsckMode.Repair })
            {
                VolumeLock? lck = mode == FsckMode.CheckOnly ? null : WindowsDisks.LockVolumes(disk.Number, source.Offset, source.Length);
                try
                {
                    Step("e2fsck " + string.Join(' ', E2fsck.Arguments(source, mode, windows: true)));
                    var result = await E2fsck.RunAsync(source, mode);
                    Step($"exit {result.ExitCode}\n{result.Output}");
                    Assert(result.IsClean, $"e2fsck {mode} is clean");
                }
                finally
                {
                    lck?.Dispose();
                }
            }

            using (var volume = OpenedVolume.Open(source, new VolumeOpenOptions { ReadOnly = true }))
            {
                using var h = volume.FileSystem.Open("/card/data.bin", FileOpenMode.Read);
                var back = new byte[h.Length];
                h.Read(0, back);
                Assert(back.AsSpan().SequenceEqual(data), "data read back");
                Assert(volume.FileSystem.List("/card").Count == 50, "50 entries");
            }

            Step("PASSED");
            return 0;
        }
        catch (Exception ex)
        {
            Step("FAILED: " + ex);
            return 1;
        }
        finally
        {
            Directory.CreateDirectory(SettingsService.DataFolder);
            await File.WriteAllLinesAsync(LogPath, log);
        }
    }

    private static void Assert(bool condition, string what)
    {
        if (!condition)
        {
            throw new InvalidOperationException("Check failed: " + what);
        }
    }
}
