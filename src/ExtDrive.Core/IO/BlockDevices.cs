using Microsoft.Win32.SafeHandles;

namespace ExtDrive.Core.IO;

/// <summary>
/// Random-access storage: a disk, a partition window of a disk, or an image file. Offsets and lengths are
/// arbitrary (implementations align them to sectors when the hardware needs it). Thread safe.
/// </summary>
public interface IBlockDevice : IDisposable
{
    /// <summary>Size in bytes.</summary>
    long Length { get; }

    /// <summary>Logical sector size (512 or 4096).</summary>
    int SectorSize { get; }

    bool CanWrite { get; }

    /// <summary>Human-readable origin ("\\.\PhysicalDrive2", "C:\images\card.img").</summary>
    string Description { get; }

    /// <summary>Fills <paramref name="buffer"/> completely; throws <see cref="IOException"/> past the end.</summary>
    void Read(long offset, Span<byte> buffer);

    void Write(long offset, ReadOnlySpan<byte> data);

    /// <summary>Writes caches of the device (FlushFileBuffers).</summary>
    void Flush();
}

public static class BlockDeviceExtensions
{
    public static byte[] ReadBytes(this IBlockDevice device, long offset, int count)
    {
        var buffer = new byte[count];
        device.Read(offset, buffer);
        return buffer;
    }

    /// <summary>Reads what is available: the part past the end of the device is left zero.</summary>
    public static byte[] ReadBytesClamped(this IBlockDevice device, long offset, int count)
    {
        var buffer = new byte[count];
        if (offset >= device.Length || offset < 0)
        {
            return buffer;
        }

        int n = (int)Math.Min(count, device.Length - offset);
        device.Read(offset, buffer.AsSpan(0, n));
        return buffer;
    }
}

/// <summary>Image file (raw disk or partition image).</summary>
public sealed class FileBlockDevice : IBlockDevice
{
    private readonly SafeFileHandle _handle;
    private readonly long _length;

    public FileBlockDevice(string path, bool writable)
    {
        Description = path;
        CanWrite = writable;
        _handle = File.OpenHandle(
            path,
            FileMode.Open,
            writable ? FileAccess.ReadWrite : FileAccess.Read,
            writable ? FileShare.Read : FileShare.ReadWrite,
            FileOptions.RandomAccess);
        _length = RandomAccess.GetLength(_handle);
    }

    public long Length => _length;

    public int SectorSize => 512;

    public bool CanWrite { get; }

    public string Description { get; }

    public void Read(long offset, Span<byte> buffer)
    {
        if (offset < 0 || offset + buffer.Length > _length)
        {
            throw new IOException($"Read past the end of {Description} (offset {offset}, {buffer.Length} bytes).");
        }

        while (buffer.Length > 0)
        {
            int n = RandomAccess.Read(_handle, buffer, offset);
            if (n <= 0)
            {
                throw new EndOfStreamException($"Unexpected end of {Description}.");
            }

            buffer = buffer[n..];
            offset += n;
        }
    }

    public void Write(long offset, ReadOnlySpan<byte> data)
    {
        if (!CanWrite)
        {
            throw new IOException($"{Description} is opened read-only.");
        }

        if (offset < 0 || offset + data.Length > _length)
        {
            throw new IOException($"Write past the end of {Description}.");
        }

        RandomAccess.Write(_handle, data, offset);
    }

    public void Flush()
    {
        if (CanWrite)
        {
            RandomAccess.FlushToDisk(_handle);
        }
    }

    public void Dispose() => _handle.Dispose();
}

/// <summary>A window (partition) of another device. Does not own the parent unless asked to.</summary>
public sealed class SubBlockDevice : IBlockDevice
{
    private readonly IBlockDevice _parent;
    private readonly bool _ownsParent;

    public SubBlockDevice(IBlockDevice parent, long offset, long length, bool ownsParent = false)
    {
        if (offset < 0 || length < 0 || offset + length > parent.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(length), $"The window {offset}+{length} does not fit into {parent.Description}.");
        }

        _parent = parent;
        _ownsParent = ownsParent;
        Offset = offset;
        Length = length;
    }

    public IBlockDevice Parent => _parent;

    public long Offset { get; }

    public long Length { get; }

    public int SectorSize => _parent.SectorSize;

    public bool CanWrite => _parent.CanWrite;

    public string Description => $"{_parent.Description} @ {Offset}";

    public void Read(long offset, Span<byte> buffer)
    {
        if (offset < 0 || offset + buffer.Length > Length)
        {
            throw new IOException($"Read past the end of the partition ({offset}+{buffer.Length} > {Length}).");
        }

        _parent.Read(Offset + offset, buffer);
    }

    public void Write(long offset, ReadOnlySpan<byte> data)
    {
        if (offset < 0 || offset + data.Length > Length)
        {
            throw new IOException($"Write past the end of the partition ({offset}+{data.Length} > {Length}).");
        }

        _parent.Write(Offset + offset, data);
    }

    public void Flush() => _parent.Flush();

    public void Dispose()
    {
        if (_ownsParent)
        {
            _parent.Dispose();
        }
    }
}

/// <summary>In-memory device (tests).</summary>
public sealed class MemoryBlockDevice(byte[] data, bool writable = true) : IBlockDevice
{
    public byte[] Data { get; } = data;

    public long Length => Data.Length;

    public int SectorSize => 512;

    public bool CanWrite { get; } = writable;

    public string Description => "memory";

    public void Read(long offset, Span<byte> buffer)
    {
        if (offset < 0 || offset + buffer.Length > Data.Length)
        {
            throw new IOException("Read past the end of the memory device.");
        }

        Data.AsSpan((int)offset, buffer.Length).CopyTo(buffer);
    }

    public void Write(long offset, ReadOnlySpan<byte> data)
    {
        if (!CanWrite || offset < 0 || offset + data.Length > Data.Length)
        {
            throw new IOException("Write outside of the memory device.");
        }

        data.CopyTo(Data.AsSpan((int)offset));
    }

    public void Flush()
    {
    }

    public void Dispose()
    {
    }
}
