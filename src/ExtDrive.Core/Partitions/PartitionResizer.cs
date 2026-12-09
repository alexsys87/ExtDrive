using System.Buffers.Binary;
using System.Text;
using ExtDrive.Core.FileSystems;
using ExtDrive.Core.IO;

namespace ExtDrive.Core.Partitions;

/// <summary>
/// Changes the end of a partition in place (the start never moves): MBR primary partitions and GPT entries.
/// Logical partitions (inside an extended partition) are not resized.
/// </summary>
public static class PartitionResizer
{
    /// <summary>
    /// Largest length the partition can have without touching another partition; its current length when it cannot be
    /// resized (<paramref name="reason"/> then says why).
    /// </summary>
    public static long MaxLength(IBlockDevice device, PartitionEntry entry, out string? reason)
    {
        reason = null;
        switch (entry.Scheme)
        {
            case PartitionScheme.Mbr:
            {
                if (entry.Number is < 1 or > 4)
                {
                    reason = "Logical partitions cannot be resized.";
                    return entry.Length;
                }

                var mbr = ReadMbr(device, entry, out long unit);
                long start = entry.Offset / unit;
                long limit = Math.Min(device.Length / unit, start + uint.MaxValue);
                for (int i = 0; i < 4; i++)
                {
                    int e = 446 + (i * 16);
                    long otherStart = BinaryPrimitives.ReadUInt32LittleEndian(mbr.AsSpan(e + 8));
                    if (i != entry.Number - 1 && mbr[e + 4] != 0 && otherStart > start)
                    {
                        limit = Math.Min(limit, otherStart);
                    }
                }

                return Math.Max(entry.Length, (limit - start) * unit);
            }

            case PartitionScheme.Gpt:
            {
                var gpt = Gpt.Read(device);
                var e = gpt.Entry(entry.Number - 1);
                long first = (long)BinaryPrimitives.ReadUInt64LittleEndian(e[32..]);
                if (first * gpt.LbaSize != entry.Offset)
                {
                    throw new FsException(FsError.Corrupt, "The partition table changed since the disk was scanned.");
                }

                long limit = gpt.LastUsable;
                for (int i = 0; i < gpt.Count; i++)
                {
                    var other = gpt.Entry(i);
                    if (i == entry.Number - 1 || new Guid(other[..16]) == Guid.Empty)
                    {
                        continue;
                    }

                    long otherFirst = (long)BinaryPrimitives.ReadUInt64LittleEndian(other[32..]);
                    if (otherFirst > first)
                    {
                        limit = Math.Min(limit, otherFirst - 1);
                    }
                }

                return Math.Max(entry.Length, (limit - first + 1) * gpt.LbaSize);
            }

            default:
                reason = "The device has no partition table.";
                return entry.Length;
        }
    }

    /// <summary>Sets the partition length (rounded up to whole sectors). Fails if that overlaps anything.</summary>
    public static void Resize(IBlockDevice device, PartitionEntry entry, long newLength)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(newLength);
        long max = MaxLength(device, entry, out var reason);
        if (reason is not null)
        {
            throw new FsException(FsError.NotSupported, reason);
        }

        if (newLength > max)
        {
            throw new FsException(FsError.NoSpace, $"Partition {entry.Number} can grow to {max} bytes at most, {newLength} requested.");
        }

        if (entry.Scheme == PartitionScheme.Mbr)
        {
            var mbr = ReadMbr(device, entry, out long unit);
            long start = entry.Offset / unit;
            long count = (newLength + unit - 1) / unit;
            int e = 446 + ((entry.Number - 1) * 16);
            BinaryPrimitives.WriteUInt32LittleEndian(mbr.AsSpan(e + 12), (uint)count);
            WriteChs(mbr.AsSpan(e + 5, 3), start + count - 1);
            device.Write(0, mbr);
        }
        else
        {
            var gpt = Gpt.Read(device);
            var e = gpt.Entry(entry.Number - 1);
            long first = (long)BinaryPrimitives.ReadUInt64LittleEndian(e[32..]);
            long last = first + ((newLength + gpt.LbaSize - 1) / gpt.LbaSize) - 1;
            BinaryPrimitives.WriteUInt64LittleEndian(e[40..], (ulong)last);
            gpt.Write(device);
        }

        device.Flush();
    }

    private static byte[] ReadMbr(IBlockDevice device, PartitionEntry entry, out long unit)
    {
        unit = device.SectorSize;
        var mbr = device.ReadBytes(0, 512);
        int e = 446 + ((entry.Number - 1) * 16);
        if (mbr[510] != 0x55 || mbr[511] != 0xAA || mbr[e + 4] == 0
            || BinaryPrimitives.ReadUInt32LittleEndian(mbr.AsSpan(e + 8)) * unit != entry.Offset)
        {
            throw new FsException(FsError.Corrupt, "The partition table changed since the disk was scanned.");
        }

        return mbr;
    }

    /// <summary>CHS address with the usual 255 heads × 63 sectors geometry; FE FF FF beyond cylinder 1023.</summary>
    private static void WriteChs(Span<byte> chs, long lba)
    {
        long cylinder = lba / (255 * 63);
        if (cylinder > 1023)
        {
            chs[0] = 0xFE;
            chs[1] = 0xFF;
            chs[2] = 0xFF;
            return;
        }

        long head = lba / 63 % 255;
        long sector = (lba % 63) + 1;
        chs[0] = (byte)head;
        chs[1] = (byte)(sector | ((cylinder >> 2) & 0xC0));
        chs[2] = (byte)(cylinder & 0xFF);
    }

    /// <summary>Primary GPT header and entry table, with the backup header's location.</summary>
    private sealed class Gpt
    {
        private byte[] _header = [];
        private byte[] _table = [];
        private int _entrySize;

        public int LbaSize { get; private set; }

        public int Count { get; private set; }

        public long LastUsable { get; private set; }

        public Span<byte> Entry(int index)
        {
            if (index < 0 || index >= Count)
            {
                throw new FsException(FsError.Corrupt, "The partition table changed since the disk was scanned.");
            }

            return _table.AsSpan(index * _entrySize, _entrySize);
        }

        public static Gpt Read(IBlockDevice device)
        {
            foreach (int lbaSize in new[] { device.SectorSize, 512, 4096 }.Distinct())
            {
                if (device.Length < lbaSize * 3L)
                {
                    continue;
                }

                var header = device.ReadBytes(lbaSize, lbaSize);
                if (Encoding.ASCII.GetString(header, 0, 8) != "EFI PART" || !HeaderValid(header))
                {
                    continue;
                }

                long entriesLba = (long)BinaryPrimitives.ReadUInt64LittleEndian(header.AsSpan(72));
                int count = (int)BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(80));
                int entrySize = (int)BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(84));
                if (entrySize < 128 || entrySize > 4096 || count is <= 0 or > 1024)
                {
                    continue;
                }

                var table = device.ReadBytes(entriesLba * lbaSize, count * entrySize);
                if (GptCrc32.Compute(table) != BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(88)))
                {
                    throw new FsException(FsError.Corrupt, "The GPT partition entries are damaged (checksum mismatch).");
                }

                return new Gpt
                {
                    _header = header,
                    _table = table,
                    _entrySize = entrySize,
                    LbaSize = lbaSize,
                    Count = count,
                    LastUsable = (long)BinaryPrimitives.ReadUInt64LittleEndian(header.AsSpan(48)),
                };
            }

            throw new FsException(FsError.Corrupt, "No valid GPT header was found.");
        }

        private static bool HeaderValid(byte[] header)
        {
            int size = (int)BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(12));
            if (size < 92 || size > header.Length)
            {
                return false;
            }

            var copy = header.AsSpan(0, size).ToArray();
            copy.AsSpan(16, 4).Clear();
            return GptCrc32.Compute(copy) == BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(16));
        }

        private static void Seal(byte[] header, uint tableCrc)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(88), tableCrc);
            int size = (int)BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(12));
            header.AsSpan(16, 4).Clear();
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(16), GptCrc32.Compute(header.AsSpan(0, size)));
        }

        /// <summary>Writes the entries and headers, primary and backup.</summary>
        public void Write(IBlockDevice device)
        {
            uint crc = GptCrc32.Compute(_table);

            // Backup first: if writing stops halfway, the primary still describes the old layout consistently.
            long backupLba = (long)BinaryPrimitives.ReadUInt64LittleEndian(_header.AsSpan(32));
            if (backupLba > 1 && (backupLba + 1) * LbaSize <= device.Length)
            {
                var backup = device.ReadBytes(backupLba * LbaSize, LbaSize);
                if (Encoding.ASCII.GetString(backup, 0, 8) == "EFI PART")
                {
                    long backupEntries = (long)BinaryPrimitives.ReadUInt64LittleEndian(backup.AsSpan(72));
                    device.Write(backupEntries * LbaSize, _table);
                    Seal(backup, crc);
                    device.Write(backupLba * LbaSize, backup);
                }
            }

            long entriesLba = (long)BinaryPrimitives.ReadUInt64LittleEndian(_header.AsSpan(72));
            device.Write(entriesLba * LbaSize, _table);
            Seal(_header, crc);
            device.Write(LbaSize, _header);
        }
    }
}
