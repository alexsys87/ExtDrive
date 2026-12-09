using System.Buffers.Binary;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using ExtDrive.Core.IO;
using Microsoft.Win32.SafeHandles;
using static ExtDrive.Core.Windows.Win32;

namespace ExtDrive.Core.Windows;

/// <summary>STORAGE_BUS_TYPE.</summary>
public enum StorageBusType
{
    Unknown = 0,
    Scsi = 1,
    Atapi = 2,
    Ata = 3,
    Ieee1394 = 4,
    Ssa = 5,
    Fibre = 6,
    Usb = 7,
    Raid = 8,
    IScsi = 9,
    Sas = 10,
    Sata = 11,
    Sd = 12,
    Mmc = 13,
    Virtual = 14,
    FileBackedVirtual = 15,
    Spaces = 16,
    Nvme = 17,
    Scm = 18,
    Ufs = 19,
}

/// <summary>A Windows volume (with or without a drive letter) and where it lies on a disk.</summary>
public sealed record WindowsVolume(string GuidPath, int DiskNumber, long Offset, long Length, IReadOnlyList<string> MountPoints)
{
    public string? DriveLetter => MountPoints.FirstOrDefault(m => m.Length == 3 && m[1] == ':');
}

/// <summary>A physical disk (card reader, USB stick, external or internal drive).</summary>
public sealed record WindowsDisk
{
    public int Number { get; init; }

    public string Path => $@"\\.\PhysicalDrive{Number}";

    public string Vendor { get; init; } = string.Empty;

    public string Product { get; init; } = string.Empty;

    public string Serial { get; init; } = string.Empty;

    public long Size { get; init; }

    public int SectorSize { get; init; } = 512;

    public StorageBusType BusType { get; init; }

    public bool RemovableMedia { get; init; }

    /// <summary>Holds the Windows system volume: never written to.</summary>
    public bool IsSystem { get; init; }

    /// <summary>SD/MMC card, USB, FireWire or a device reporting removable media.</summary>
    public bool IsExternal => RemovableMedia || BusType is StorageBusType.Usb or StorageBusType.Sd or StorageBusType.Mmc or StorageBusType.Ieee1394;

    public string Model => string.Join(' ', new[] { Vendor, Product }.Where(s => s.Length > 0));
}

/// <summary>Disk enumeration, raw access helpers, volume locking and safe removal on Windows.</summary>
[SupportedOSPlatform("windows")]
public static class WindowsDisks
{
    public const int MaxDisks = 64;

    /// <summary>All disks with media. Requires administrator rights for full information.</summary>
    public static IReadOnlyList<WindowsDisk> Enumerate()
    {
        var systemDisks = SystemDiskNumbers();
        var result = new List<WindowsDisk>();
        for (int i = 0; i < MaxDisks; i++)
        {
            using var handle = Open($@"\\.\PhysicalDrive{i}", 0);
            if (handle.IsInvalid)
            {
                continue;
            }

            var geometry = Ioctl(handle, IoctlDiskGetDriveGeometryEx, default, 256);
            if (geometry is null || geometry.Length < 32)
            {
                continue; // no media (empty card reader)
            }

            int sectorSize = (int)BinaryPrimitives.ReadUInt32LittleEndian(geometry.AsSpan(20));
            long size = BinaryPrimitives.ReadInt64LittleEndian(geometry.AsSpan(24));
            if (size <= 0)
            {
                continue;
            }

            var disk = new WindowsDisk
            {
                Number = i,
                Size = size,
                SectorSize = sectorSize is 512 or 1024 or 2048 or 4096 ? sectorSize : 512,
                IsSystem = systemDisks.Contains(i),
            };

            var query = new byte[12]; // STORAGE_PROPERTY_QUERY: StorageDeviceProperty, standard query
            var descriptor = Ioctl(handle, IoctlStorageQueryProperty, query, 1024);
            if (descriptor is { Length: >= 32 })
            {
                disk = disk with
                {
                    RemovableMedia = descriptor[10] != 0,
                    Vendor = DescriptorString(descriptor, 12),
                    Product = DescriptorString(descriptor, 16),
                    Serial = DescriptorString(descriptor, 24),
                    BusType = (StorageBusType)BinaryPrimitives.ReadInt32LittleEndian(descriptor.AsSpan(28)),
                };
            }

            result.Add(disk);
        }

        return result;
    }

    private static string DescriptorString(byte[] descriptor, int offsetField)
    {
        int offset = (int)BinaryPrimitives.ReadUInt32LittleEndian(descriptor.AsSpan(offsetField));
        if (offset <= 0 || offset >= descriptor.Length)
        {
            return string.Empty;
        }

        int end = Array.IndexOf(descriptor, (byte)0, offset);
        if (end < 0)
        {
            end = descriptor.Length;
        }

        return Encoding.ASCII.GetString(descriptor, offset, end - offset).Trim();
    }

    /// <summary>Disks that hold the Windows volume.</summary>
    public static HashSet<int> SystemDiskNumbers()
    {
        var result = new HashSet<int>();
        string system = Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\";
        using var handle = Open($@"\\.\{system.TrimEnd('\\')}", 0);
        if (!handle.IsInvalid)
        {
            foreach (var (disk, _, _) in DiskExtents(handle))
            {
                result.Add(disk);
            }
        }

        return result;
    }

    private static List<(int Disk, long Offset, long Length)> DiskExtents(SafeFileHandle volume)
    {
        var result = new List<(int, long, long)>();
        var data = Ioctl(volume, IoctlVolumeGetVolumeDiskExtents, default, 8 + (24 * 32));
        if (data is null || data.Length < 8)
        {
            return result;
        }

        int count = (int)BinaryPrimitives.ReadUInt32LittleEndian(data);
        for (int i = 0; i < count && 8 + ((i + 1) * 24) <= data.Length; i++)
        {
            var e = data.AsSpan(8 + (i * 24));
            result.Add(((int)BinaryPrimitives.ReadUInt32LittleEndian(e), BinaryPrimitives.ReadInt64LittleEndian(e[8..]), BinaryPrimitives.ReadInt64LittleEndian(e[16..])));
        }

        return result;
    }

    /// <summary>All volumes Windows knows, with their disk extents (volumes spanning disks are listed once per extent).</summary>
    public static unsafe IReadOnlyList<WindowsVolume> EnumerateVolumes()
    {
        var result = new List<WindowsVolume>();
        char* name = stackalloc char[512];
        IntPtr find = FindFirstVolumeW(name, 512);
        if (find == new IntPtr(-1))
        {
            return result;
        }

        try
        {
            do
            {
                string guidPath = Utf16Z(name, 512); // \\?\Volume{...}\
                var mountPoints = MountPoints(guidPath);
                using var handle = Open(guidPath.TrimEnd('\\'), 0);
                if (handle.IsInvalid)
                {
                    continue;
                }

                foreach (var (disk, offset, length) in DiskExtents(handle))
                {
                    result.Add(new WindowsVolume(guidPath, disk, offset, length, mountPoints));
                }
            }
            while (FindNextVolumeW(find, name, 512));
        }
        finally
        {
            FindVolumeClose(find);
        }

        return result;
    }

    private static unsafe List<string> MountPoints(string guidPath)
    {
        var result = new List<string>();
        char* buffer = stackalloc char[1024];
        if (!GetVolumePathNamesForVolumeNameW(guidPath, buffer, 1024, out uint returned))
        {
            return result;
        }

        int start = 0;
        for (int i = 0; i < Math.Min(returned, 1024u); i++)
        {
            if (buffer[i] == '\0')
            {
                if (i > start)
                {
                    result.Add(new string(buffer, start, i - start));
                }

                start = i + 1;
            }
        }

        return result;
    }

    /// <summary>
    /// Opens a disk for raw access. Windows refuses writes inside a mounted volume: lock the volumes in the
    /// range first (<see cref="LockVolumes"/>).
    /// </summary>
    public static WindowsDiskDevice OpenDisk(WindowsDisk disk, bool writable)
    {
        if (writable && disk.IsSystem)
        {
            throw new UnauthorizedAccessException("The system disk is never opened for writing.");
        }

        return new WindowsDiskDevice(disk.Path, disk.Size, disk.SectorSize, writable);
    }

    /// <summary>
    /// Locks and dismounts every Windows volume overlapping the byte range of the disk (FAT partitions of the card,
    /// RAW volumes Windows created for ext partitions). The locks are held until the result is disposed.
    /// </summary>
    public static VolumeLock LockVolumes(int diskNumber, long offset, long length)
    {
        var lck = new VolumeLock();
        foreach (var volume in EnumerateVolumes())
        {
            if (volume.DiskNumber != diskNumber || volume.Offset >= offset + length || volume.Offset + volume.Length <= offset)
            {
                continue;
            }

            lck.Add(volume);
        }

        return lck;
    }

    /// <summary>
    /// Safe removal of the disk: like "Eject" in Explorer. Close every file system of the disk first.
    /// Returns null on success or the reason the eject was refused.
    /// </summary>
    public static unsafe string? Eject(int diskNumber)
    {
        // Media of card readers can be ejected directly.
        using (var disk = Open($@"\\.\PhysicalDrive{diskNumber}", GenericRead))
        {
            if (!disk.IsInvalid)
            {
                FlushFileBuffers(disk);
            }
        }

        uint? devInst = FindDiskDevInst(diskNumber);
        if (devInst is null)
        {
            return "The disk device was not found.";
        }

        const int vetoLength = 260;
        char* veto = stackalloc char[vetoLength];
        int r = CM_Request_Device_EjectW(devInst.Value, out int vetoType, veto, vetoLength, 0);
        if (r == 0 && vetoType == 0)
        {
            return null;
        }

        if (CM_Get_Parent(out uint parent, devInst.Value, 0) == 0)
        {
            veto[0] = '\0';
            r = CM_Request_Device_EjectW(parent, out vetoType, veto, vetoLength, 0);
            if (r == 0 && vetoType == 0)
            {
                return null;
            }
        }

        // Card readers: the reader stays, the card can be ejected as media.
        using (var disk = Open($@"\\.\PhysicalDrive{diskNumber}", GenericRead))
        {
            if (!disk.IsInvalid && Ioctl(disk, IoctlStorageEjectMedia))
            {
                return null;
            }
        }

        string vetoName = Utf16Z(veto, vetoLength);
        return vetoName.Length > 0 ? $"Windows refused: {vetoName} (veto {vetoType})" : $"Windows refused (CONFIGRET {r}, veto {vetoType}).";
    }

    private static unsafe uint? FindDiskDevInst(int diskNumber)
    {
        Guid iface = DiskInterface;
        IntPtr set = SetupDiGetClassDevsW(ref iface, IntPtr.Zero, IntPtr.Zero, DigcfPresent | DigcfDeviceInterface);
        if (set == new IntPtr(-1))
        {
            return null;
        }

        byte* detail = stackalloc byte[2048];
        try
        {
            for (uint index = 0; ; index++)
            {
                var data = new DeviceInterfaceData { Size = (uint)Marshal.SizeOf<DeviceInterfaceData>() };
                if (!SetupDiEnumDeviceInterfaces(set, IntPtr.Zero, ref iface, index, ref data))
                {
                    return null;
                }

                var info = new DevInfoData { Size = (uint)Marshal.SizeOf<DevInfoData>() };
                new Span<byte>(detail, 2048).Clear();
                *(uint*)detail = IntPtr.Size == 8 ? 8u : 6u; // cbSize of SP_DEVICE_INTERFACE_DETAIL_DATA_W
                if (!SetupDiGetDeviceInterfaceDetailW(set, ref data, detail, 2048, out _, ref info))
                {
                    continue;
                }

                string path = Utf16Z((char*)(detail + 4), 1020);
                using var handle = Open(path, 0);
                if (handle.IsInvalid)
                {
                    continue;
                }

                var number = Ioctl(handle, IoctlStorageGetDeviceNumber, default, 12);
                if (number is { Length: >= 8 } && BinaryPrimitives.ReadInt32LittleEndian(number.AsSpan(4)) == diskNumber)
                {
                    return info.DevInst;
                }
            }
        }
        finally
        {
            SetupDiDestroyDeviceInfoList(set);
        }
    }

    public static bool IsAdministrator()
    {
        using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
        return new System.Security.Principal.WindowsPrincipal(identity).IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
    }
}

/// <summary>Locked and dismounted Windows volumes; disposing unlocks them (Windows remounts on next access).</summary>
[SupportedOSPlatform("windows")]
public sealed class VolumeLock : IDisposable
{
    private readonly List<(WindowsVolume Volume, SafeFileHandle Handle)> _locked = [];

    /// <summary>Volumes that could not be locked (still in use by some program).</summary>
    public List<WindowsVolume> Failed { get; } = [];

    public IReadOnlyList<WindowsVolume> Locked => _locked.Select(l => l.Volume).ToList();

    internal void Add(WindowsVolume volume)
    {
        var handle = Open(volume.GuidPath.TrimEnd('\\'), GenericRead | GenericWrite);
        if (handle.IsInvalid)
        {
            handle.Dispose();
            Failed.Add(volume);
            return;
        }

        bool locked = false;
        for (int attempt = 0; attempt < 10 && !locked; attempt++)
        {
            locked = Ioctl(handle, FsctlLockVolume);
            if (!locked)
            {
                Thread.Sleep(100);
            }
        }

        // Dismounting works even without the lock (open handles of other programs become invalid).
        bool dismounted = Ioctl(handle, FsctlDismountVolume);
        if (!locked && !dismounted)
        {
            handle.Dispose();
            Failed.Add(volume);
            return;
        }

        _locked.Add((volume, handle));
    }

    public void Dispose()
    {
        foreach (var (_, handle) in _locked)
        {
            Ioctl(handle, FsctlUnlockVolume);
            handle.Dispose();
        }

        _locked.Clear();
    }
}

/// <summary>Raw access to \\.\PhysicalDriveN with sector alignment done here.</summary>
[SupportedOSPlatform("windows")]
public sealed unsafe class WindowsDiskDevice : IBlockDevice
{
    private const int ChunkSize = 1 << 20;
    private readonly SafeFileHandle _handle;
    private readonly object _gate = new();
    private byte* _buffer;

    internal WindowsDiskDevice(string path, long size, int sectorSize, bool writable)
    {
        Description = path;
        Length = size;
        SectorSize = sectorSize;
        CanWrite = writable;
        _handle = CreateFileW(path, GenericRead | (writable ? GenericWrite : 0), FileShareRead | FileShareWrite, IntPtr.Zero,
            OpenExisting, FileFlagNoBuffering | FileFlagWriteThrough, IntPtr.Zero);
        if (_handle.IsInvalid)
        {
            int error = Marshal.GetLastWin32Error();
            _handle.Dispose();
            throw new IOException($"Cannot open {path}: {new Win32Exception(error).Message}", error);
        }

        _buffer = (byte*)NativeMemory.AlignedAlloc(ChunkSize, 4096);
    }

    public long Length { get; }

    public int SectorSize { get; }

    public bool CanWrite { get; }

    public string Description { get; }

    private void Transfer(long position, int count, bool write)
    {
        var overlapped = default(NativeOverlapped);
        overlapped.OffsetLow = (int)(position & 0xFFFFFFFF);
        overlapped.OffsetHigh = (int)(position >> 32);
        uint done;
        bool ok = write
            ? WriteFile(_handle, _buffer, (uint)count, out done, &overlapped)
            : ReadFile(_handle, _buffer, (uint)count, out done, &overlapped);
        if (!ok || done != count)
        {
            int error = ok ? 0 : Marshal.GetLastWin32Error();
            string reason = ok ? $"{done} of {count} bytes" : new Win32Exception(error).Message;
            throw new IOException($"{(write ? "Write" : "Read")} error on {Description} at {position}: {reason}", error);
        }
    }

    public void Read(long offset, Span<byte> buffer)
    {
        if (offset < 0 || offset + buffer.Length > Length)
        {
            throw new IOException($"Read past the end of {Description}.");
        }

        long ss = SectorSize;
        long start = offset / ss * ss;
        long end = (offset + buffer.Length + ss - 1) / ss * ss;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_buffer == null, this);
            for (long pos = start; pos < end; pos += ChunkSize)
            {
                int n = (int)Math.Min(ChunkSize, end - pos);
                Transfer(pos, n, write: false);
                long from = Math.Max(pos, offset);
                long to = Math.Min(pos + n, offset + buffer.Length);
                new ReadOnlySpan<byte>(_buffer + (from - pos), (int)(to - from)).CopyTo(buffer[(int)(from - offset)..]);
            }
        }
    }

    public void Write(long offset, ReadOnlySpan<byte> data)
    {
        if (!CanWrite)
        {
            throw new IOException($"{Description} is opened read-only.");
        }

        if (offset < 0 || offset + data.Length > Length)
        {
            throw new IOException($"Write past the end of {Description}.");
        }

        long ss = SectorSize;
        long start = offset / ss * ss;
        long end = (offset + data.Length + ss - 1) / ss * ss;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_buffer == null, this);
            for (long pos = start; pos < end; pos += ChunkSize)
            {
                int n = (int)Math.Min(ChunkSize, end - pos);
                long from = Math.Max(pos, offset);
                long to = Math.Min(pos + n, offset + data.Length);
                if (from > pos || to < pos + n)
                {
                    Transfer(pos, n, write: false); // partial sectors: read-modify-write
                }

                data.Slice((int)(from - offset), (int)(to - from)).CopyTo(new Span<byte>(_buffer + (from - pos), (int)(to - from)));
                Transfer(pos, n, write: true);
            }
        }
    }

    public void Flush()
    {
        if (CanWrite)
        {
            FlushFileBuffers(_handle);
        }
    }

    /// <summary>Makes Windows re-read the partition table after it was changed (IOCTL_DISK_UPDATE_PROPERTIES).</summary>
    public bool UpdateProperties()
    {
        const uint IoctlDiskUpdateProperties = 0x70140;
        lock (_gate)
        {
            return DeviceIoControl(_handle, IoctlDiskUpdateProperties, null, 0, null, 0, out _, IntPtr.Zero);
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_buffer != null)
            {
                NativeMemory.AlignedFree(_buffer);
                _buffer = null;
            }

            _handle.Dispose();
        }
    }
}
