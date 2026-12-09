using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace ExtDrive.Core.Ext;

/// <summary>
/// P/Invoke declarations of extdrive_native (lwext4 + native/extdrive/extdrive.c). The library is
/// extdrive_native.dll on Windows and libextdrive_native.so on Linux (tests).
/// lwext4 keeps global state and is not thread safe: every call is made under <see cref="Gate"/>.
/// </summary>
internal static unsafe class ExtNative
{
    public const string Library = "extdrive_native";
    public const int AbiVersion = 1;

    /// <summary>Serializes all calls into lwext4 (process-wide).</summary>
    public static readonly object Gate = new();

    // lwext4 open flags (Linux values, CONFIG_HAVE_OWN_OFLAGS=1).
    public const int ORdOnly = 0;
    public const int OWrOnly = 1;
    public const int ORdWr = 2;
    public const int OCreat = 0x40;
    public const int OExcl = 0x80;
    public const int OTrunc = 0x200;
    public const int OAppend = 0x400;

    [StructLayout(LayoutKind.Sequential)]
    public unsafe struct XdFsInfo
    {
        public ulong BlockSize;
        public ulong BlocksCount;
        public ulong FreeBlocks;
        public ulong InodesCount;
        public ulong FreeInodes;
        public ulong FeatureCompat;
        public ulong FeatureIncompat;
        public ulong FeatureRoCompat;
        public ulong ReadOnly;
        public ulong JournalActive;
        public fixed byte VolumeName[24];
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct XdStat
    {
        public ulong Ino;
        public ulong Mode;
        public ulong Uid;
        public ulong Gid;
        public ulong Size;
        public ulong Links;
        public long Atime;
        public long Mtime;
        public long Ctime;
        public long Crtime;
        public ulong Dev;
        public ulong Flags;
    }

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    public static extern int xd_abi_version();

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    public static extern int xd_mount(ulong size, uint sectorSize, IntPtr read, IntPtr write, IntPtr flush, IntPtr ctx, int readOnly, out IntPtr volume);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    public static extern int xd_umount(IntPtr volume);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    public static extern int xd_needs_recovery(IntPtr volume);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    public static extern int xd_recover(IntPtr volume);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    public static extern int xd_journal_start(IntPtr volume);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    public static extern int xd_flush(IntPtr volume);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    public static extern int xd_info(IntPtr volume, out XdFsInfo info);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    public static extern int xd_stat_path(IntPtr volume, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, out XdStat stat);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    public static extern int xd_lstat_exists(IntPtr volume, [MarshalAs(UnmanagedType.LPUTF8Str)] string path);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    public static extern int xd_dir_open(IntPtr volume, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, out IntPtr dir);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    public static extern int xd_dir_next(IntPtr dir, byte* name, uint nameCapacity, out uint ino, out uint type);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    public static extern void xd_dir_close(IntPtr dir);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    public static extern int xd_open(IntPtr volume, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags, out IntPtr file);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    public static extern int xd_pread(IntPtr file, ulong offset, byte* buffer, uint length, out uint done);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    public static extern int xd_pwrite(IntPtr file, ulong offset, byte* buffer, uint length, out uint done);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    public static extern int xd_fsize(IntPtr file, out ulong size);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    public static extern int xd_ftruncate(IntPtr file, ulong size);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    public static extern int xd_close(IntPtr file);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    public static extern int xd_mkdir(IntPtr volume, [MarshalAs(UnmanagedType.LPUTF8Str)] string path);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    public static extern int xd_rmdir_recursive(IntPtr volume, [MarshalAs(UnmanagedType.LPUTF8Str)] string path);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    public static extern int xd_unlink(IntPtr volume, [MarshalAs(UnmanagedType.LPUTF8Str)] string path);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    public static extern int xd_rename(IntPtr volume, [MarshalAs(UnmanagedType.LPUTF8Str)] string from, [MarshalAs(UnmanagedType.LPUTF8Str)] string to);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    public static extern int xd_link(IntPtr volume, [MarshalAs(UnmanagedType.LPUTF8Str)] string existing, [MarshalAs(UnmanagedType.LPUTF8Str)] string linkPath);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    public static extern int xd_symlink(IntPtr volume, [MarshalAs(UnmanagedType.LPUTF8Str)] string target, [MarshalAs(UnmanagedType.LPUTF8Str)] string path);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    public static extern int xd_readlink(IntPtr volume, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, byte* buffer, uint capacity, out uint length);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    public static extern int xd_mknod(IntPtr volume, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, uint type, uint dev);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    public static extern int xd_chmod(IntPtr volume, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, uint mode);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    public static extern int xd_chown(IntPtr volume, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, uint uid, uint gid);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    public static extern int xd_set_times(IntPtr volume, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, long atime, long mtime, long ctime);

    /// <summary>The device behind a mounted volume, passed to the callbacks through a GCHandle.</summary>
    public sealed class DeviceContext(IO.IBlockDevice device)
    {
        public IO.IBlockDevice Device { get; } = device;

        /// <summary>Last exception of a callback: the real cause behind an EIO from lwext4.</summary>
        public Exception? LastError { get; set; }
    }

    public static IntPtr ReadCallbackPointer => (IntPtr)(delegate* unmanaged[Cdecl]<IntPtr, ulong, IntPtr, uint, int>)&ReadCallback;

    public static IntPtr WriteCallbackPointer => (IntPtr)(delegate* unmanaged[Cdecl]<IntPtr, ulong, IntPtr, uint, int>)&WriteCallback;

    public static IntPtr FlushCallbackPointer => (IntPtr)(delegate* unmanaged[Cdecl]<IntPtr, int>)&FlushCallback;

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static int ReadCallback(IntPtr ctx, ulong offset, IntPtr buffer, uint length)
    {
        DeviceContext? context = null;
        try
        {
            context = (DeviceContext)GCHandle.FromIntPtr(ctx).Target!;
            context.Device.Read((long)offset, new Span<byte>((void*)buffer, checked((int)length)));
            return 0;
        }
        catch (Exception ex)
        {
            if (context is not null)
            {
                context.LastError = ex;
            }

            return 1;
        }
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static int WriteCallback(IntPtr ctx, ulong offset, IntPtr buffer, uint length)
    {
        DeviceContext? context = null;
        try
        {
            context = (DeviceContext)GCHandle.FromIntPtr(ctx).Target!;
            context.Device.Write((long)offset, new ReadOnlySpan<byte>((void*)buffer, checked((int)length)));
            return 0;
        }
        catch (Exception ex)
        {
            if (context is not null)
            {
                context.LastError = ex;
            }

            return 1;
        }
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static int FlushCallback(IntPtr ctx)
    {
        DeviceContext? context = null;
        try
        {
            context = (DeviceContext)GCHandle.FromIntPtr(ctx).Target!;
            context.Device.Flush();
            return 0;
        }
        catch (Exception ex)
        {
            if (context is not null)
            {
                context.LastError = ex;
            }

            return 1;
        }
    }
}
