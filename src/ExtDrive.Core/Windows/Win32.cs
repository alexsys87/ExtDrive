using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace ExtDrive.Core.Windows;

/// <summary>Win32 declarations for raw disk access, volume locking and device ejection.</summary>
[SupportedOSPlatform("windows")]
internal static unsafe class Win32
{
    public const uint GenericRead = 0x80000000;
    public const uint GenericWrite = 0x40000000;
    public const uint FileShareRead = 1;
    public const uint FileShareWrite = 2;
    public const uint OpenExisting = 3;
    public const uint FileFlagWriteThrough = 0x80000000;
    public const uint FileFlagNoBuffering = 0x20000000;

    public const uint IoctlStorageQueryProperty = 0x2D1400;
    public const uint IoctlStorageGetDeviceNumber = 0x2D1080;
    public const uint IoctlStorageEjectMedia = 0x2D4808;
    public const uint IoctlDiskGetDriveGeometryEx = 0x700A0;
    public const uint IoctlDiskGetLengthInfo = 0x7405C;
    public const uint IoctlDiskUpdateProperties = 0x70140;
    public const uint IoctlVolumeGetVolumeDiskExtents = 0x560000;
    public const uint FsctlLockVolume = 0x90018;
    public const uint FsctlUnlockVolume = 0x9001C;
    public const uint FsctlDismountVolume = 0x90020;

    public const int ErrorMoreData = 234;
    public const int ErrorNoMoreFiles = 18;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern SafeFileHandle CreateFileW(string fileName, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool DeviceIoControl(SafeFileHandle device, uint code, void* inBuffer, uint inSize, void* outBuffer, uint outSize, out uint returned, IntPtr overlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool ReadFile(SafeFileHandle file, byte* buffer, uint toRead, out uint read, NativeOverlapped* overlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool WriteFile(SafeFileHandle file, byte* buffer, uint toWrite, out uint written, NativeOverlapped* overlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool FlushFileBuffers(SafeFileHandle file);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern IntPtr FindFirstVolumeW(char* volumeName, uint length);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern bool FindNextVolumeW(IntPtr find, char* volumeName, uint length);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool FindVolumeClose(IntPtr find);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern bool GetVolumePathNamesForVolumeNameW(string volumeName, char* names, uint length, out uint returned);

    // SetupAPI / CfgMgr32 (ejection)
    public const uint DigcfPresent = 0x2;
    public const uint DigcfDeviceInterface = 0x10;
    public static readonly Guid DiskInterface = new("53F56307-B6BF-11D0-94F2-00A0C91EFB8B");

    [StructLayout(LayoutKind.Sequential)]
    public struct DeviceInterfaceData
    {
        public uint Size;
        public Guid InterfaceClassGuid;
        public uint Flags;
        public IntPtr Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct DevInfoData
    {
        public uint Size;
        public Guid ClassGuid;
        public uint DevInst;
        public IntPtr Reserved;
    }

    [DllImport("setupapi.dll", SetLastError = true)]
    public static extern IntPtr SetupDiGetClassDevsW(ref Guid classGuid, IntPtr enumerator, IntPtr parent, uint flags);

    [DllImport("setupapi.dll", SetLastError = true)]
    public static extern bool SetupDiEnumDeviceInterfaces(IntPtr devInfo, IntPtr devInfoData, ref Guid interfaceClass, uint index, ref DeviceInterfaceData data);

    [DllImport("setupapi.dll", SetLastError = true)]
    public static extern bool SetupDiGetDeviceInterfaceDetailW(IntPtr devInfo, ref DeviceInterfaceData data, byte* detail, uint detailSize, out uint required, ref DevInfoData devInfoData);

    [DllImport("setupapi.dll", SetLastError = true)]
    public static extern bool SetupDiDestroyDeviceInfoList(IntPtr devInfo);

    [DllImport("cfgmgr32.dll")]
    public static extern int CM_Get_Parent(out uint parent, uint devInst, uint flags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    public static extern int CM_Request_Device_EjectW(uint devInst, out int vetoType, StringBuilder? vetoName, int nameLength, uint flags);

    public static SafeFileHandle Open(string path, uint access)
    {
        return CreateFileW(path, access, FileShareRead | FileShareWrite, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
    }

    /// <summary>DeviceIoControl into a byte array; null on failure.</summary>
    public static byte[]? Ioctl(SafeFileHandle handle, uint code, ReadOnlySpan<byte> input, int outputSize)
    {
        var output = new byte[outputSize];
        fixed (byte* inp = input)
        fixed (byte* outp = output)
        {
            if (!DeviceIoControl(handle, code, inp, (uint)input.Length, outp, (uint)outputSize, out uint returned, IntPtr.Zero))
            {
                return null;
            }

            return returned == outputSize ? output : output.AsSpan(0, (int)returned).ToArray();
        }
    }

    public static bool Ioctl(SafeFileHandle handle, uint code)
    {
        return DeviceIoControl(handle, code, null, 0, null, 0, out _, IntPtr.Zero);
    }

    public static string Utf16Z(char* buffer, int capacity)
    {
        int n = 0;
        while (n < capacity && buffer[n] != '\0')
        {
            n++;
        }

        return new string(buffer, 0, n);
    }
}
