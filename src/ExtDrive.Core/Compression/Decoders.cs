// Decoders of the SquashFS compressors. Taken from FsForge (github.com/alexsys87/FsForge,
// src/FsForge.Core/Compression/Codecs.cs), decode side only.
using System.Buffers;
using System.Buffers.Binary;
using System.IO.Compression;
using ExtDrive.Core.FileSystems;

namespace ExtDrive.Core.Compression;

/// <summary>Decoder of one SquashFS block. Instances are not thread safe.</summary>
public interface IBlockDecoder
{
    /// <summary>Decompresses a block; returns the number of bytes written to <paramref name="dst"/>.</summary>
    int Decompress(ReadOnlySpan<byte> src, Span<byte> dst);
}

public sealed class ZlibDecoder : IBlockDecoder
{
    public int Decompress(ReadOnlySpan<byte> src, Span<byte> dst)
    {
        byte[] rented = ArrayPool<byte>.Shared.Rent(src.Length);
        try
        {
            src.CopyTo(rented);
            using var ms = new MemoryStream(rented, 0, src.Length, false);
            using var z = new ZLibStream(ms, CompressionMode.Decompress);
            int total = 0;
            while (total < dst.Length)
            {
                int n = z.Read(dst[total..]);
                if (n <= 0) break;
                total += n;
            }
            if (total == dst.Length)
            {
                Span<byte> one = stackalloc byte[1];
                if (z.Read(one) > 0) throw new FsException("Corrupt gzip block: output is larger than expected.");
            }
            return total;
        }
        catch (InvalidDataException ex)
        {
            throw new FsException("Corrupt gzip block.", ex);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }
}

public sealed class XzDecoder : IBlockDecoder
{
    private readonly LzmaDecoder _decoder = new();

    public int Decompress(ReadOnlySpan<byte> src, Span<byte> dst)
    {
        if (src.Length < 12 + 8 + 12 || !src[..6].SequenceEqual(XzFormat.HeaderMagic))
            throw new FsException("Corrupt XZ block: bad stream header.");
        if (Crc32.Compute(src.Slice(6, 2)) != BinaryPrimitives.ReadUInt32LittleEndian(src[8..]))
            throw new FsException("Corrupt XZ block: stream header checksum mismatch.");
        int checkType = src[7] & 0x0F;
        int pos = 12;
        int total = 0;
        while (true)
        {
            if (pos >= src.Length) throw new FsException("Corrupt XZ block: truncated stream.");
            if (src[pos] == 0) break;       // index indicator: no more blocks
            XzFormat.BlockHeader bh = XzFormat.ParseBlockHeader(src[pos..]);
            pos += bh.HeaderSize;
            Span<byte> output = dst[total..];
            int produced = XzFormat.DecodeLzma2(_decoder, src[pos..], output, out int consumed);
            for (int i = bh.Filters.Length - 1; i >= 0; i--) Bcj.Apply(bh.Filters[i], output[..produced], encode: false);
            pos += consumed;
            pos += (4 - (consumed & 3)) & 3;
            if (checkType == 1)
            {
                if (pos + 4 > src.Length) throw new FsException("Corrupt XZ block: truncated check.");
                if (Crc32.Compute(output[..produced]) != BinaryPrimitives.ReadUInt32LittleEndian(src[pos..]))
                    throw new FsException("Corrupt XZ block: data checksum mismatch.");
            }
            pos += XzFormat.CheckSize(checkType);
            total += produced;
        }
        return total;
    }
}

/// <summary>Legacy "lzma" SquashFS compressor: LZMA_ALONE streams.</summary>
public sealed class LzmaAloneDecoder : IBlockDecoder
{
    private readonly LzmaDecoder _decoder = new();

    public int Decompress(ReadOnlySpan<byte> src, Span<byte> dst)
    {
        if (src.Length < 13 + 5) throw new FsException("Corrupt LZMA block.");
        _decoder.SetProps(src[0]);
        _decoder.ResetDictionary();
        long size = BinaryPrimitives.ReadInt64LittleEndian(src[5..]);
        if (size > dst.Length) throw new FsException("Corrupt LZMA block: output is larger than expected.");
        return _decoder.Decode(dst, 0, 0, size < 0 ? -1 : (int)size, src[13..]);
    }
}

public sealed class Lz4Decoder : IBlockDecoder
{
    public int Decompress(ReadOnlySpan<byte> src, Span<byte> dst)
    {
        int ip = 0, op = 0;
        try
        {
            while (true)
            {
                int token = src[ip++];
                int litLen = token >> 4;
                if (litLen == 15)
                {
                    int b;
                    do { b = src[ip++]; litLen += b; } while (b == 255);
                }
                src.Slice(ip, litLen).CopyTo(dst[op..]);
                ip += litLen;
                op += litLen;
                if (ip >= src.Length) break;
                int offset = src[ip] | (src[ip + 1] << 8);
                ip += 2;
                int matchLen = token & 15;
                if (matchLen == 15)
                {
                    int b;
                    do { b = src[ip++]; matchLen += b; } while (b == 255);
                }
                matchLen += 4;
                int from = op - offset;
                if (offset == 0 || from < 0 || op + matchLen > dst.Length) throw new FsException("Corrupt LZ4 block.");
                if (offset >= matchLen)
                {
                    dst.Slice(from, matchLen).CopyTo(dst[op..]);
                    op += matchLen;
                }
                else
                {
                    for (int i = 0; i < matchLen; i++) dst[op++] = dst[from++];
                }
            }
        }
        catch (Exception ex) when (ex is IndexOutOfRangeException or ArgumentException)
        {
            throw new FsException("Corrupt LZ4 block.");
        }
        return op;
    }
}

/// <summary>LZO1X decompressor.</summary>
public sealed class LzoDecoder : IBlockDecoder
{
    public int Decompress(ReadOnlySpan<byte> src, Span<byte> dst)
    {
        try
        {
            return Decode(src, dst);
        }
        catch (Exception ex) when (ex is IndexOutOfRangeException or ArgumentException)
        {
            throw new FsException("Corrupt LZO block.");
        }
    }

    private static int Decode(ReadOnlySpan<byte> src, Span<byte> dst)
    {
        int ip = 0, op = 0;
        int t;
        int mPos;
        // 0: start of main loop, 1: after a literal run, 2: match (t holds the instruction), 3: match_next
        int step = 0;

        if (src[ip] > 17)
        {
            t = src[ip++] - 17;
            if (t < 4)
            {
                step = 3;
            }
            else
            {
                src.Slice(ip, t).CopyTo(dst[op..]);
                ip += t;
                op += t;
                step = 1;
            }
        }
        else
        {
            t = 0;
        }

        while (true)
        {
            if (step == 0)
            {
                t = src[ip++];
                if (t >= 16)
                {
                    step = 2;
                }
                else
                {
                    if (t == 0)
                    {
                        while (src[ip] == 0) { t += 255; ip++; }
                        t += 15 + src[ip++];
                    }
                    t += 3;
                    src.Slice(ip, t).CopyTo(dst[op..]);
                    ip += t;
                    op += t;
                    step = 1;
                }
            }

            if (step == 1)
            {
                t = src[ip++];
                if (t >= 16)
                {
                    step = 2;
                }
                else
                {
                    mPos = op - (1 + 0x0800) - (t >> 2) - (src[ip++] << 2);
                    if (mPos < 0) throw new FsException("Corrupt LZO block.");
                    dst[op++] = dst[mPos++];
                    dst[op++] = dst[mPos++];
                    dst[op++] = dst[mPos];
                    step = 4;
                }
            }

            if (step == 2)
            {
                int len;
                if (t >= 64)
                {
                    mPos = op - 1 - ((t >> 2) & 7) - (src[ip++] << 3);
                    len = (t >> 5) - 1 + 2;
                }
                else if (t >= 32)
                {
                    t &= 31;
                    if (t == 0)
                    {
                        while (src[ip] == 0) { t += 255; ip++; }
                        t += 31 + src[ip++];
                    }
                    mPos = op - 1 - ((src[ip] >> 2) + (src[ip + 1] << 6));
                    ip += 2;
                    len = t + 2;
                }
                else if (t >= 16)
                {
                    mPos = op - ((t & 8) << 11);
                    t &= 7;
                    if (t == 0)
                    {
                        while (src[ip] == 0) { t += 255; ip++; }
                        t += 7 + src[ip++];
                    }
                    mPos -= (src[ip] >> 2) + (src[ip + 1] << 6);
                    ip += 2;
                    if (mPos == op) return op;      // end of stream
                    mPos -= 0x4000;
                    len = t + 2;
                }
                else
                {
                    mPos = op - 1 - (t >> 2) - (src[ip++] << 2);
                    len = 2;
                }
                if (mPos < 0 || op + len > dst.Length) throw new FsException("Corrupt LZO block.");
                for (int i = 0; i < len; i++) dst[op++] = dst[mPos++];
                step = 4;
            }

            if (step == 4)
            {
                t = src[ip - 2] & 3;
                if (t == 0)
                {
                    step = 0;
                    continue;
                }
                step = 3;
            }

            if (step == 3)
            {
                // Copy 1..3 literals that follow a match, then read the next instruction.
                for (int i = 0; i < t; i++) dst[op++] = src[ip++];
                t = src[ip++];
                step = 2;
            }
        }
    }
}

public sealed class ZstdDecoder : IBlockDecoder, IDisposable
{
    private readonly ZstdSharp.Decompressor _decompressor = new();

    public int Decompress(ReadOnlySpan<byte> src, Span<byte> dst)
    {
        try
        {
            if (!_decompressor.TryUnwrap(src, dst, out int written))
                throw new FsException("Corrupt Zstandard block: output is larger than expected.");
            return written;
        }
        catch (ZstdSharp.ZstdException ex)
        {
            throw new FsException("Corrupt Zstandard block.", ex);
        }
    }

    public void Dispose() => _decompressor.Dispose();
}
