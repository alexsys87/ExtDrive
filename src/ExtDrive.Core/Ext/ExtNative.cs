using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace ExtDrive.Core.Ext;

/// <summary>
/// P/Invoke declarations of extdrive_native (lwext4 + native/extdrive/extdrive.c). The library is
/// extdrive_native.dll on Windows and libextdrive_native.so on Linux (tests).
/// lwext4 keeps global state and is not thread safe: every call is made under <see cref="Gate"/>.
/// </summary>
internal static unsafe partial class ExtNative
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

    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    [UnmanagedCallConv(CallConvs = new[] { typeof(CallConvCdecl) })]
    public static partial int xd_abi_version();

    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    [UnmanagedCallConv(CallConvs = new[] { typeof(CallConvCdecl) })]
    public static partial int xd_mount(ulong size, uint sectorSize, IntPtr read, IntPtr write, IntPtr flush, IntPtr ctx, int readOnly, out IntPtr volume);

    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    [UnmanagedCallConv(CallConvs = new[] { typeof(CallConvCdecl) })]
    public static partial int xd_umount(IntPtr volume);

    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    [UnmanagedCallConv(CallConvs = new[] { typeof(CallConvCdecl) })]
    public static partial int xd_needs_recovery(IntPtr volume);

    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    [UnmanagedCallConv(CallConvs = new[] { typeof(CallConvCdecl) })]
    public static partial int xd_recover(IntPtr volume);

    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    [UnmanagedCallConv(CallConvs = new[] { typeof(CallConvCdecl) })]
    public static partial int xd_journal_start(IntPtr volume);

    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    [UnmanagedCallConv(CallConvs = new[] { typeof(CallConvCdecl) })]
    public static partial int xd_flush(IntPtr volume);

    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    [UnmanagedCallConv(CallConvs = new[] { typeof(CallConvCdecl) })]
    public static partial int xd_info(IntPtr volume, out XdFsInfo info);

    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    [UnmanagedCallConv(CallConvs = new[] { typeof(CallConvCdecl) })]
    public static partial int xd_stat_path(IntPtr volume, string path, out XdStat stat);

    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    [UnmanagedCallConv(CallConvs = new[] { typeof(CallConvCdecl) })]
    public static partial int xd_lstat_exists(IntPtr volume, string path);

    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    [UnmanagedCallConv(CallConvs = new[] { typeof(CallConvCdecl) })]
    public static partial int xd_dir_open(IntPtr volume, string path, out IntPtr dir);

    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    [UnmanagedCallConv(CallConvs = new[] { typeof(CallConvCdecl) })]
    public static partial int xd_dir_next(IntPtr dir, byte* name, uint nameCapacity, out uint ino, out uint type);

    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    [UnmanagedCallConv(CallConvs = new[] { typeof(CallConvCdecl) })]
    public static partial void xd_dir_close(IntPtr dir);

    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    [UnmanagedCallConv(CallConvs = new[] { typeof(CallConvCdecl) })]
    public static partial int xd_open(IntPtr volume, string path, int flags, out IntPtr file);

    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    [UnmanagedCallConv(CallConvs = new[] { typeof(CallConvCdecl) })]
    public static partial int xd_pread(IntPtr file, ulong offset, byte* buffer, uint length, out uint done);

    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    [UnmanagedCallConv(CallConvs = new[] { typeof(CallConvCdecl) })]
    public static partial int xd_pwrite(IntPtr file, ulong offset, byte* buffer, uint length, out uint done);

    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    [UnmanagedCallConv(CallConvs = new[] { typeof(CallConvCdecl) })]
    public static partial int xd_fsize(IntPtr file, out ulong size);

    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    [UnmanagedCallConv(CallConvs = new[] { typeof(CallConvCdecl) })]
    public static partial int xd_ftruncate(IntPtr file, ulong size);

    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    [UnmanagedCallConv(CallConvs = new[] { typeof(CallConvCdecl) })]
    public static partial int xd_close(IntPtr file);

    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    [UnmanagedCallConv(CallConvs = new[] { typeof(CallConvCdecl) })]
    public static partial int xd_mkdir(IntPtr volume, string path);

    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    [UnmanagedCallConv(CallConvs = new[] { typeof(CallConvCdecl) })]
    public static partial int xd_rmdir_recursive(IntPtr volume, string path);

    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    [UnmanagedCallConv(CallConvs = new[] { typeof(CallConvCdecl) })]
    public static partial int xd_unlink(IntPtr volume, string path);

    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    [UnmanagedCallConv(CallConvs = new[] { typeof(CallConvCdecl) })]
    public static partial int xd_rename(IntPtr volume, string from, string to);

    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    [UnmanagedCallConv(CallConvs = new[] { typeof(CallConvCdecl) })]
    public static partial int xd_link(IntPtr volume, string existing, string linkPath);

    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    [UnmanagedCallConv(CallConvs = new[] { typeof(CallConvCdecl) })]
    public static partial int xd_symlink(IntPtr volume, string target, string path);

    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    [UnmanagedCallConv(CallConvs = new[] { typeof(CallConvCdecl) })]
    public static partial int xd_readlink(IntPtr volume, string path, byte* buffer, uint capacity, out uint length);

    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    [UnmanagedCallConv(CallConvs = new[] { typeof(CallConvCdecl) })]
    public static partial int xd_mknod(IntPtr volume, string path, uint type, uint dev);

    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    [UnmanagedCallConv(CallConvs = new[] { typeof(CallConvCdecl) })]
    public static partial int xd_chmod(IntPtr volume, string path, uint mode);

    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    [UnmanagedCallConv(CallConvs = new[] { typeof(CallConvCdecl) })]
    public static partial int xd_chown(IntPtr volume, string path, uint uid, uint gid);

    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    [UnmanagedCallConv(CallConvs = new[] { typeof(CallConvCdecl) })]
    public static partial int xd_set_times(IntPtr volume, string path, long atime, long mtime, long ctime);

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
