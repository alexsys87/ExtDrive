using System.Buffers.Binary;
using System.Text;
using ExtDrive.Core.IO;

namespace ExtDrive.Core.Partitions;

public enum PartitionScheme
{
    /// <summary>No partition table: the file system starts at the beginning of the device.</summary>
    None,
    Mbr,
    Gpt,
}

/// <summary>A partition found in the partition table of a disk or disk image.</summary>
public sealed record PartitionEntry
{
    /// <summary>1-based number in table order (MBR: 1–4 primary, 5+ logical; GPT: entry index + 1).</summary>
    public int Number { get; init; }

    public PartitionScheme Scheme { get; init; }

    /// <summary>Byte offset from the start of the device.</summary>
    public long Offset { get; init; }

    public long Length { get; init; }

    /// <summary>MBR type byte (0 for GPT).</summary>
    public byte MbrType { get; init; }

    public Guid GptType { get; init; }

    public Guid GptId { get; init; }

    /// <summary>GPT partition name.</summary>
    public string Name { get; init; } = string.Empty;

    public bool IsBootable { get; init; }

    /// <summary>Short description of the type ("Linux", "EFI System", "W95 FAT32 (LBA)").</summary>
    public string TypeName => Scheme == PartitionScheme.Gpt ? PartitionTypes.GptName(GptType) : PartitionTypes.MbrName(MbrType);
}

/// <summary>Reads MBR (with logical partitions) and GPT partition tables.</summary>
public static class PartitionTable
{
    private const long MaxLogical = 128;

    /// <summary>
    /// Partitions of the device. Empty list if there is no valid table. GPT is used when the MBR is protective
    /// (type 0xEE) and a valid GPT header is found.
    /// </summary>
    public static IReadOnlyList<PartitionEntry> Read(IBlockDevice device, out PartitionScheme scheme)
    {
        scheme = PartitionScheme.None;
        if (device.Length < 1024)
        {
            return [];
        }

        byte[] mbr = device.ReadBytes(0, 512);
        if (mbr[510] != 0x55 || mbr[511] != 0xAA)
        {
            // GPT without a protective MBR is not valid, but try it anyway (some tools write it so).
            var gptOnly = TryReadGpt(device);
            if (gptOnly is not null)
            {
                scheme = PartitionScheme.Gpt;
                return gptOnly;
            }

            return [];
        }

        bool protective = false;
        for (int i = 0; i < 4; i++)
        {
            if (mbr[446 + (i * 16) + 4] == 0xEE)
            {
                protective = true;
            }
        }

        if (protective)
        {
            // A protective MBR without a valid GPT (damaged headers) has nothing usable.
            var gpt = TryReadGpt(device);
            if (gpt is null)
            {
                return [];
            }

            scheme = PartitionScheme.Gpt;
            return gpt;
        }

        if (!LooksLikeMbr(mbr, device))
        {
            return [];
        }

        scheme = PartitionScheme.Mbr;
        return ReadMbr(device, mbr);
    }

    /// <summary>
    /// A boot sector of a FAT/NTFS volume also ends with 55 AA: accept the table only if every used entry has a
    /// sane status byte and lies inside the device.
    /// </summary>
    private static bool LooksLikeMbr(byte[] mbr, IBlockDevice device)
    {
        long sectors = device.Length / 512;
        int used = 0;
        for (int i = 0; i < 4; i++)
        {
            int e = 446 + (i * 16);
            byte status = mbr[e];
            byte type = mbr[e + 4];
            uint start = BinaryPrimitives.ReadUInt32LittleEndian(mbr.AsSpan(e + 8));
            uint count = BinaryPrimitives.ReadUInt32LittleEndian(mbr.AsSpan(e + 12));
            if (type == 0)
            {
                continue;
            }

            if (status is not (0x00 or 0x80))
            {
                return false;
            }

            if (start == 0 || count == 0 || start >= sectors)
            {
                return false;
            }

            used++;
        }

        return used > 0;
    }

    private static List<PartitionEntry> ReadMbr(IBlockDevice device, byte[] mbr)
    {
        // MBR offsets are in 512-byte units for 512e/512n disks; 4Kn disks use 4096-byte LBAs.
        long unit = device.SectorSize;
        var result = new List<PartitionEntry>();
        int logicalNumber = 5;
        for (int i = 0; i < 4; i++)
        {
            int e = 446 + (i * 16);
            byte type = mbr[e + 4];
            if (type == 0)
            {
                continue;
            }

            long start = BinaryPrimitives.ReadUInt32LittleEndian(mbr.AsSpan(e + 8)) * unit;
            long length = BinaryPrimitives.ReadUInt32LittleEndian(mbr.AsSpan(e + 12)) * unit;
            if (type is 0x05 or 0x0F or 0x85)
            {
                ReadLogical(device, start, unit, result, ref logicalNumber);
                continue;
            }

            length = Math.Min(length, device.Length - start);
            if (length <= 0)
            {
                continue;
            }

            result.Add(new PartitionEntry
            {
                Number = i + 1,
                Scheme = PartitionScheme.Mbr,
                Offset = start,
                Length = length,
                MbrType = type,
                IsBootable = mbr[e] == 0x80,
            });
        }

        return result;
    }

    private static void ReadLogical(IBlockDevice device, long extendedStart, long unit, List<PartitionEntry> result, ref int number)
    {
        long ebr = extendedStart;
        var seen = new HashSet<long>();
        for (int n = 0; n < MaxLogical && ebr > 0 && ebr + 512 <= device.Length && seen.Add(ebr); n++)
        {
            byte[] sector = device.ReadBytes(ebr, 512);
            if (sector[510] != 0x55 || sector[511] != 0xAA)
            {
                return;
            }

            byte type = sector[446 + 4];
            long start = ebr + (BinaryPrimitives.ReadUInt32LittleEndian(sector.AsSpan(446 + 8)) * unit);
            long length = BinaryPrimitives.ReadUInt32LittleEndian(sector.AsSpan(446 + 12)) * unit;
            if (type != 0 && length > 0 && start < device.Length)
            {
                result.Add(new PartitionEntry
                {
                    Number = number++,
                    Scheme = PartitionScheme.Mbr,
                    Offset = start,
                    Length = Math.Min(length, device.Length - start),
                    MbrType = type,
                    IsBootable = sector[446] == 0x80,
                });
            }

            // The second entry links to the next EBR, relative to the start of the extended partition.
            byte nextType = sector[446 + 16 + 4];
            long next = BinaryPrimitives.ReadUInt32LittleEndian(sector.AsSpan(446 + 16 + 8)) * unit;
            if (nextType is not (0x05 or 0x0F or 0x85) || next == 0)
            {
                return;
            }

            ebr = extendedStart + next;
        }
    }

    private static List<PartitionEntry>? TryReadGpt(IBlockDevice device)
    {
        foreach (int lbaSize in new[] { device.SectorSize, 512, 4096 }.Distinct())
        {
            if (device.Length < lbaSize * 3L)
            {
                continue;
            }

            byte[] header = device.ReadBytes(lbaSize, 512);
            if (Encoding.ASCII.GetString(header, 0, 8) != "EFI PART")
            {
                continue;
            }

            uint headerSize = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(12));
            if (headerSize is < 92 or > 512)
            {
                continue;
            }

            uint storedCrc = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(16));
            var copy = header.AsSpan(0, (int)headerSize).ToArray();
            copy.AsSpan(16, 4).Clear();
            if (GptCrc32.Compute(copy) != storedCrc)
            {
                continue;
            }

            long entriesLba = (long)BinaryPrimitives.ReadUInt64LittleEndian(header.AsSpan(72));
            uint count = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(80));
            uint entrySize = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(84));
            if (entrySize < 128 || entrySize > 4096 || count == 0 || count > 1024)
            {
                continue;
            }

            long tableOffset = entriesLba * lbaSize;
            long tableBytes = (long)count * entrySize;
            if (tableOffset <= 0 || tableOffset + tableBytes > device.Length)
            {
                continue;
            }

            byte[] table = device.ReadBytes(tableOffset, (int)tableBytes);
            var result = new List<PartitionEntry>();
            for (int i = 0; i < count; i++)
            {
                var e = table.AsSpan(i * (int)entrySize, (int)entrySize);
                var type = new Guid(e[..16]);
                if (type == Guid.Empty)
                {
                    continue;
                }

                long first = (long)BinaryPrimitives.ReadUInt64LittleEndian(e[32..]);
                long last = (long)BinaryPrimitives.ReadUInt64LittleEndian(e[40..]);
                if (last < first)
                {
                    continue;
                }

                long offset = first * lbaSize;
                long length = (last - first + 1) * lbaSize;
                if (offset >= device.Length)
                {
                    continue;
                }

                string name = Encoding.Unicode.GetString(e.Slice(56, 72)).TrimEnd('\0');
                ulong attributes = BinaryPrimitives.ReadUInt64LittleEndian(e[48..]);
                result.Add(new PartitionEntry
                {
                    Number = i + 1,
                    Scheme = PartitionScheme.Gpt,
                    Offset = offset,
                    Length = Math.Min(length, device.Length - offset),
                    GptType = type,
                    GptId = new Guid(e.Slice(16, 16)),
                    Name = name,
                    IsBootable = (attributes & 0x4) != 0,
                });
            }

            return result;
        }

        return null;
    }
}

/// <summary>Names of common partition types.</summary>
public static class PartitionTypes
{
    public static readonly Guid LinuxData = new("0FC63DAF-8483-4772-8E79-3D69D8477DE4");
    public static readonly Guid EfiSystem = new("C12A7328-F81F-11D2-BA4B-00A0C93EC93B");
    public static readonly Guid MicrosoftBasicData = new("EBD0A0A2-B9E5-4433-87C0-68B6B72699C7");
    public static readonly Guid MicrosoftReserved = new("E3C9E316-0B5C-4DB8-817D-F92DF00215AE");
    public static readonly Guid LinuxSwap = new("0657FD6D-A4AB-43C4-84E5-0933C84B4F4F");
    public static readonly Guid LinuxRootX64 = new("4F68BCE3-E8CD-4DB1-96E7-FBCAF984B709");
    public static readonly Guid LinuxRootArm64 = new("B921B045-1DF0-41C3-AF44-4C6F280D3FAE");
    public static readonly Guid LinuxHome = new("933AC7E1-2EB4-4F13-B844-0E14E2AEF915");
    public static readonly Guid BiosBoot = new("21686148-6449-6E6F-744E-656564454649");

    public static string GptName(Guid type)
    {
        if (type == LinuxData)
        {
            return "Linux";
        }

        if (type == EfiSystem)
        {
            return "EFI System";
        }

        if (type == MicrosoftBasicData)
        {
            return "Basic data";
        }

        if (type == MicrosoftReserved)
        {
            return "Microsoft reserved";
        }

        if (type == LinuxSwap)
        {
            return "Linux swap";
        }

        if (type == LinuxRootX64 || type == LinuxRootArm64)
        {
            return "Linux root";
        }

        if (type == LinuxHome)
        {
            return "Linux home";
        }

        if (type == BiosBoot)
        {
            return "BIOS boot";
        }

        return type.ToString();
    }

    public static string MbrName(byte type) => type switch
    {
        0x01 => "FAT12",
        0x04 or 0x06 or 0x0E => "FAT16",
        0x07 => "NTFS/exFAT",
        0x0B or 0x0C => "FAT32",
        0x82 => "Linux swap",
        0x83 => "Linux",
        0x8E => "Linux LVM",
        0xA5 => "FreeBSD",
        0xEE => "GPT protective",
        0xEF => "EFI System",
        0xFD => "Linux RAID",
        _ => $"0x{type:X2}",
    };
}

/// <summary>CRC-32 (IEEE 802.3), as used by GPT and xz.</summary>
public static class GptCrc32
{
    private static readonly uint[] Table = CreateTable();

    private static uint[] CreateTable()
    {
        var table = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            uint c = i;
            for (int k = 0; k < 8; k++)
            {
                c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            }

            table[i] = c;
        }

        return table;
    }

    public static uint Update(uint crc, ReadOnlySpan<byte> data)
    {
        crc = ~crc;
        foreach (byte b in data)
        {
            crc = Table[(crc ^ b) & 0xFF] ^ (crc >> 8);
        }

        return ~crc;
    }

    public static uint Compute(ReadOnlySpan<byte> data) => Update(0, data);
}
