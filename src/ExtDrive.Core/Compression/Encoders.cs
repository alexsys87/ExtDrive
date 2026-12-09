// Compressors of the SquashFS block formats. Taken from FsForge (github.com/alexsys87/FsForge),
// src/FsForge.Core/Compression/Codecs.cs (the Compress halves of its codecs).
using System.Buffers.Binary;

namespace ExtDrive.Core.Compression;

/// <summary>Block compressor used by the SquashFS writer. Instances are not thread safe; create one per worker.</summary>
public interface IBlockEncoder
{
    /// <summary>
    /// Compresses a block. Returns the compressed size, or -1 when the result does not fit into
    /// <paramref name="dst"/> (the caller then stores the block uncompressed).
    /// </summary>
    int Compress(ReadOnlySpan<byte> src, Span<byte> dst);
}

/// <summary>zlib (SquashFS "gzip").</summary>
public sealed class ZlibEncoder(int level = 9) : IBlockEncoder
{
    private readonly int _level = Math.Clamp(level, 1, 9);

    public int Compress(ReadOnlySpan<byte> src, Span<byte> dst)
    {
        using var ms = new MemoryStream((src.Length / 2) + 64);
        using (var z = ZLibLevels.OpenZLib(ms, _level, leaveOpen: true))
        {
            z.Write(src);
        }

        if (ms.Length > dst.Length)
        {
            return -1;
        }

        ms.GetBuffer().AsSpan(0, (int)ms.Length).CopyTo(dst);
        return (int)ms.Length;
    }
}

/// <summary>XZ: one .xz stream per block, LZMA2 with optional BCJ filters (the smallest result wins).</summary>
public sealed class XzEncoder : IBlockEncoder
{
    private readonly Lzma2Encoder _encoder;
    private readonly int _dictCode;
    private readonly int _dictSize;
    private readonly BcjFilter[] _filters;
    private byte[] _work = [];
    private byte[] _filtered = [];
    private byte[] _best = [];

    /// <param name="dictionarySize">LZMA2 dictionary size advertised in the stream headers.</param>
    /// <param name="filters">BCJ filters to try for every block.</param>
    /// <param name="settings">Encoder settings.</param>
    public XzEncoder(int dictionarySize, IReadOnlyList<BcjFilter>? filters, LzmaEncoderSettings settings)
    {
        _dictSize = Math.Max(dictionarySize, 4096);
        _dictCode = XzFormat.DictCode(_dictSize);
        _filters = filters?.Where(Bcj.IsSupported).Distinct().ToArray() ?? [];
        _encoder = new Lzma2Encoder(settings);
    }

    public int Compress(ReadOnlySpan<byte> src, Span<byte> dst)
    {
        int head = XzFormat.HeaderSizeFor(1);
        int cap = head + dst.Length + XzFormat.TrailerMax + 16;
        if (_work.Length < cap)
        {
            _work = new byte[cap];
        }

        uint crc = Crc32.Compute(src);

        // Plain LZMA2 first, then every configured BCJ filter; keep the smallest stream.
        int bestLen = -1;
        int payloadCap = dst.Length - 32;
        if (payloadCap <= 0)
        {
            return -1;
        }

        int size = _encoder.Encode(src, _work, head, payloadCap, _dictSize);
        if (size >= 0)
        {
            var (start, len) = XzFormat.Wrap(_work, head, size, src.Length, crc, _dictCode, ReadOnlySpan<BcjFilter>.Empty);
            if (len <= dst.Length)
            {
                bestLen = len;
                if (_filters.Length == 0)
                {
                    _work.AsSpan(start, len).CopyTo(dst);
                    return len;
                }

                if (_best.Length < len)
                {
                    _best = new byte[Math.Max(len, dst.Length)];
                }

                _work.AsSpan(start, len).CopyTo(_best);
            }
        }

        if (_filters.Length > 0)
        {
            if (_filtered.Length < src.Length)
            {
                _filtered = new byte[src.Length];
            }

            Span<BcjFilter> one = stackalloc BcjFilter[1];
            foreach (var filter in _filters)
            {
                src.CopyTo(_filtered);
                var f = _filtered.AsSpan(0, src.Length);
                Bcj.Apply(filter, f, encode: true);
                if (f.SequenceEqual(src))
                {
                    continue; // the filter changed nothing
                }

                int limit = bestLen > 0 ? Math.Min(payloadCap, bestLen) : payloadCap;
                size = _encoder.Encode(f, _work, head, limit, _dictSize);
                if (size < 0)
                {
                    continue;
                }

                one[0] = filter;
                var (start, len) = XzFormat.Wrap(_work, head, size, src.Length, crc, _dictCode, one);
                if (len > dst.Length || (bestLen > 0 && len >= bestLen))
                {
                    continue;
                }

                bestLen = len;
                if (_best.Length < len)
                {
                    _best = new byte[Math.Max(len, dst.Length)];
                }

                _work.AsSpan(start, len).CopyTo(_best);
            }
        }

        if (bestLen < 0)
        {
            return -1;
        }

        _best.AsSpan(0, bestLen).CopyTo(dst);
        return bestLen;
    }
}

/// <summary>LZ4 block format: greedy single-probe hash compressor.</summary>
public sealed class Lz4Encoder : IBlockEncoder
{
    private const int MinMatch = 4;
    private const int MfLimit = 12;
    private const int LastLiterals = 5;

    private readonly int[] _table = new int[1 << 14];

    public int Compress(ReadOnlySpan<byte> src, Span<byte> dst)
    {
        int n = src.Length;
        int op = 0;
        int anchor = 0;
        Array.Fill(_table, -1);

        if (n >= MfLimit + 1)
        {
            int limit = n - MfLimit;
            int matchEnd = n - LastLiterals;
            int ip = 0;
            while (ip < limit)
            {
                uint v = BinaryPrimitives.ReadUInt32LittleEndian(src[ip..]);
                int h = (int)((v * 2654435761u) >> 18);
                int cand = _table[h];
                _table[h] = ip;
                if (cand >= 0 && ip - cand <= 65535 && BinaryPrimitives.ReadUInt32LittleEndian(src[cand..]) == v)
                {
                    int len = 4;
                    while (ip + len < matchEnd && src[cand + len] == src[ip + len])
                    {
                        len++;
                    }

                    if (!Emit(src, dst, ref op, anchor, ip - anchor, ip - cand, len))
                    {
                        return -1;
                    }

                    ip += len;
                    anchor = ip;
                }
                else
                {
                    ip++;
                }
            }
        }

        return Emit(src, dst, ref op, anchor, n - anchor, 0, 0) ? op : -1;
    }

    private static bool Emit(ReadOnlySpan<byte> s, Span<byte> d, ref int op, int litStart, int litLen, int offset, int matchLen)
    {
        int need = 1 + litLen + (litLen / 255) + 1 + (offset > 0 ? 2 + (matchLen / 255) + 1 : 0);
        if (op + need > d.Length)
        {
            return false;
        }

        int tokenPos = op++;
        int token;
        if (litLen >= 15)
        {
            token = 15 << 4;
            int rest = litLen - 15;
            while (rest >= 255)
            {
                d[op++] = 255;
                rest -= 255;
            }

            d[op++] = (byte)rest;
        }
        else
        {
            token = litLen << 4;
        }

        s.Slice(litStart, litLen).CopyTo(d[op..]);
        op += litLen;
        if (offset > 0)
        {
            d[op++] = (byte)offset;
            d[op++] = (byte)(offset >> 8);
            int ml = matchLen - MinMatch;
            if (ml >= 15)
            {
                token |= 15;
                ml -= 15;
                while (ml >= 255)
                {
                    d[op++] = 255;
                    ml -= 255;
                }

                d[op++] = (byte)ml;
            }
            else
            {
                token |= ml;
            }
        }

        d[tokenPos] = (byte)token;
        return true;
    }
}

/// <summary>
/// LZO1X (what the kernel's lzo1x_decompress_safe reads). Matches are searched through hash chains within the
/// last 16 KiB, which keeps every match in the two short forms of the format.
/// </summary>
public sealed class LzoEncoder : IBlockEncoder
{
    private const int HashBits = 13;
    private const int MaxDistance = 16384;
    private const int MaxChain = 48;

    private readonly int[] _head = new int[1 << HashBits];
    private int[] _prev = [];

    public int Compress(ReadOnlySpan<byte> src, Span<byte> dst)
    {
        int n = src.Length;
        if (_prev.Length < n)
        {
            _prev = new int[n];
        }

        Array.Fill(_head, -1);
        var o = new Output(dst);
        int literalStart = 0;
        int ip = 0;

        while (ip + 3 <= n)
        {
            int hash = Hash(src, ip);
            int bestLength = 0;
            int bestDistance = 0;
            int candidate = _head[hash];
            for (int chain = 0; candidate >= 0 && chain < MaxChain; chain++, candidate = _prev[candidate])
            {
                int distance = ip - candidate;
                if (distance > MaxDistance)
                {
                    break;
                }

                int length = src[candidate..].CommonPrefixLength(src[ip..]);

                // A three-byte match pays off only in the two-byte form, which reaches 2048 bytes back.
                if (length > bestLength && (length >= 4 || (length == 3 && distance <= 2048)))
                {
                    bestLength = length;
                    bestDistance = distance;
                }
            }

            _prev[ip] = _head[hash];
            _head[hash] = ip;
            if (bestLength < 3)
            {
                ip++;
                continue;
            }

            if (!o.Literals(src[literalStart..ip]) || !o.Match(bestLength, bestDistance))
            {
                return -1;
            }

            int end = ip + bestLength;
            for (ip++; ip < end && ip + 3 <= n; ip++)
            {
                int h = Hash(src, ip);
                _prev[ip] = _head[h];
                _head[h] = ip;
            }

            ip = end;
            literalStart = end;
        }

        if (!o.Literals(src[literalStart..]) || !o.End())
        {
            return -1;
        }

        return o.Length;
    }

    private static int Hash(ReadOnlySpan<byte> src, int ip) =>
        (int)(((uint)(src[ip] | (src[ip + 1] << 8) | (src[ip + 2] << 16)) * 0x9E3779B1u) >> (32 - HashBits));

    private ref struct Output(Span<byte> buffer)
    {
        private readonly Span<byte> _buffer = buffer;
        private int _length;
        private bool _afterMatch; // the last instruction was a match, whose low bits can announce up to 3 literals

        public readonly int Length => _length;

        public bool Literals(ReadOnlySpan<byte> run)
        {
            int count = run.Length;
            if (count == 0)
            {
                return true;
            }

            if (_length == 0 && count <= 238)
            {
                if (!Put(17 + count))
                {
                    return false; // only the first byte of a stream can say this
                }
            }
            else if (count <= 3 && _afterMatch)
            {
                _buffer[_length - 2] |= (byte)count;
            }
            else if (count <= 3)
            {
                return false; // cannot happen: short runs follow a match or start the stream
            }
            else if (count <= 18)
            {
                if (!Put(count - 3))
                {
                    return false;
                }
            }
            else if (!Put(0) || !Extend(count - 18))
            {
                return false;
            }

            if (_length + count > _buffer.Length)
            {
                return false;
            }

            run.CopyTo(_buffer[_length..]);
            _length += count;
            _afterMatch = false;
            return true;
        }

        public bool Match(int length, int distance)
        {
            int d = distance - 1;
            _afterMatch = true;
            if (length <= 8 && distance <= 2048)
            {
                return Put(((length - 1) << 5) | ((d & 7) << 2)) && Put(d >> 3);
            }

            if (length <= 33)
            {
                if (!Put(32 | (length - 2)))
                {
                    return false;
                }
            }
            else if (!Put(32) || !Extend(length - 33))
            {
                return false;
            }

            return Put((d << 2) & 0xFF) && Put(d >> 6);
        }

        public bool End() => Put(17) && Put(0) && Put(0);

        private bool Put(int value)
        {
            if (_length >= _buffer.Length)
            {
                return false;
            }

            _buffer[_length++] = (byte)value;
            return true;
        }

        /// <summary>A run length above what the instruction byte holds: zero bytes count 255 each, the last byte the rest.</summary>
        private bool Extend(int rest)
        {
            for (; rest > 255; rest -= 255)
            {
                if (!Put(0))
                {
                    return false;
                }
            }

            return Put(rest);
        }
    }
}

/// <summary>Zstandard.</summary>
public sealed class ZstdEncoder(int level = 15) : IBlockEncoder, IDisposable
{
    private readonly ZstdSharp.Compressor _compressor = new(Math.Clamp(level, 1, 22));

    public int Compress(ReadOnlySpan<byte> src, Span<byte> dst) =>
        _compressor.TryWrap(src, dst, out int written) ? written : -1;

    public void Dispose() => _compressor.Dispose();
}
