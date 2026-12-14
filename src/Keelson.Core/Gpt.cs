namespace Keelson;

public static class GptTypes
{
    public static readonly Guid EfiSystem = new("C12A7328-F81F-11D2-BA4B-00A0C93EC93B");
    public static readonly Guid MicrosoftReserved = new("E3C9E316-0B5C-4DB8-817D-F92DF00215AE");
    public static readonly Guid BasicData = new("EBD0A0A2-B9E5-4433-87C0-68B6B72699C7");
    public static readonly Guid WindowsRecovery = new("DE94BBA4-06D1-4D40-A16A-BFD50179D6AC");
    public static readonly Guid LogicalDiskManager = new("AF9B60A0-1431-4F62-BC68-3311714A69AD");

    public static bool IsDynamic(Guid typeId) => typeId == LogicalDiskManager;
}

public sealed record GptPartition
{
    public required Guid TypeId { get; init; }
    public required Guid UniqueId { get; init; }
    public required ulong FirstLba { get; init; }
    public required ulong LastLba { get; init; }
    public ulong Attributes { get; init; }
    public string Name { get; init; } = "";

    public ulong LengthBytes(int sectorSize) => (LastLba - FirstLba + 1) * (ulong)sectorSize;
}

public sealed record GptDisk
{
    public required int SectorSize { get; init; }
    public required ulong DiskSizeBytes { get; init; }
    public required Guid DiskId { get; init; }
    public required uint MbrSignature { get; init; }
    public required IReadOnlyList<GptPartition> Partitions { get; init; }
}

public static class GptCodec
{
    public const int EntryCount = 128;
    public const int EntrySize = 128;

    public static int EntrySectors(int sectorSize) =>
        (EntryCount * EntrySize + sectorSize - 1) / sectorSize;

    public static void Validate(BlockDevice disk, GptDisk gpt)
    {
        if (gpt.SectorSize != disk.SectorSize)
            throw new InvalidOperationException("The partition table sector size does not match the disk.");
        if (disk.Length != gpt.DiskSizeBytes)
            throw new InvalidOperationException("The partition table was built for a different disk size.");
        if (gpt.SectorSize is not (512 or 4096))
            throw new InvalidOperationException($"Keelson does not write a {gpt.SectorSize}-byte sector size.");
        if (gpt.DiskSizeBytes % (ulong)gpt.SectorSize != 0)
            throw new InvalidOperationException("The disk size is not a whole number of sectors.");
        if (gpt.DiskId == Guid.Empty)
            throw new InvalidOperationException("The target disk id is empty.");

        var sectors = gpt.DiskSizeBytes / (ulong)gpt.SectorSize;
        var entrySectors = (ulong)EntrySectors(gpt.SectorSize);
        if (sectors < entrySectors + entrySectors + 3)
            throw new InvalidOperationException("The disk is too small for a GUID partition table.");

        var firstUsable = 2 + entrySectors;
        var lastUsable = sectors - entrySectors - 2;
        ulong previousEnd = 0;
        var seen = new HashSet<Guid>();
        foreach (var partition in gpt.Partitions.OrderBy(item => item.FirstLba))
        {
            if (partition.TypeId == Guid.Empty)
                throw new InvalidOperationException("A partition is missing its type id.");
            if (partition.UniqueId == Guid.Empty || !seen.Add(partition.UniqueId))
                throw new InvalidOperationException("Partition ids must be unique and not empty.");
            if (partition.LastLba < partition.FirstLba)
                throw new InvalidOperationException($"Partition '{partition.Name}' ends before it starts.");
            if (partition.FirstLba < firstUsable || partition.LastLba > lastUsable)
                throw new InvalidOperationException($"Partition '{partition.Name}' overlaps the partition table.");
            if (previousEnd != 0 && partition.FirstLba <= previousEnd)
                throw new InvalidOperationException($"Partition '{partition.Name}' overlaps another partition.");
            previousEnd = partition.LastLba;
        }
    }

    public static void Write(BlockDevice disk, GptDisk gpt)
    {
        Validate(disk, gpt);
        var sectorSize = gpt.SectorSize;
        var sectors = gpt.DiskSizeBytes / (ulong)sectorSize;
        var entrySectors = EntrySectors(sectorSize);
        var entries = BuildEntryArray(gpt);
        var entryCrc = Crc32.Compute(entries);
        var firstUsable = 2UL + (ulong)entrySectors;
        var lastUsable = sectors - (ulong)entrySectors - 2;

        var primary = BuildHeader(sectorSize, currentLba: 1, backupLba: sectors - 1, firstUsable, lastUsable, gpt.DiskId, entryLba: 2, entryCrc);
        var backupEntryLba = sectors - (ulong)entrySectors - 1;
        var backup = BuildHeader(sectorSize, currentLba: sectors - 1, backupLba: 1, firstUsable, lastUsable, gpt.DiskId, backupEntryLba, entryCrc);
        var mbr = BuildProtectiveMbr(gpt.MbrSignature, sectors, sectorSize);
        var entryBytes = Fit(entries, entrySectors * sectorSize);

        disk.Write(0, mbr);
        disk.Write((ulong)sectorSize, primary);
        disk.Write(2UL * (ulong)sectorSize, entryBytes);
        disk.Write(backupEntryLba * (ulong)sectorSize, entryBytes);
        disk.Write((sectors - 1) * (ulong)sectorSize, backup);
    }

    public static GptDisk Read(BlockDevice disk)
    {
        InvalidDataException? primaryError = null;
        try
        {
            return ReadHeader(disk, primary: true);
        }
        catch (InvalidDataException ex)
        {
            primaryError = ex;
        }

        try
        {
            return ReadHeader(disk, primary: false);
        }
        catch (InvalidDataException ex)
        {
            throw new InvalidDataException(
                $"The disk does not contain a readable GUID partition table. Primary: {primaryError.Message} Backup: {ex.Message}",
                ex);
        }
    }

    private static GptDisk ReadHeader(BlockDevice disk, bool primary)
    {
        var sectorSize = disk.SectorSize;
        if (disk.Length % (ulong)sectorSize != 0)
            throw new InvalidDataException("The disk size is not a whole number of sectors.");
        var sectors = disk.Length / (ulong)sectorSize;
        var headerLba = primary ? 1UL : sectors - 1;
        var header = SectorIo.Read(disk, headerLba * (ulong)sectorSize, sectorSize);
        if (header.AsSpan(0, 8).SequenceEqual("EFI PART"u8) == false)
            throw new InvalidDataException(primary ? "The primary GPT header is missing." : "The backup GPT header is missing.");

        var headerCrc = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(16));
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(16), 0);
        var computed = Crc32.Compute(header.AsSpan(0, 92));
        if (computed != headerCrc)
            throw new InvalidDataException(primary ? "The primary GPT header checksum does not match." : "The backup GPT header checksum does not match.");

        var entryLba = System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(header.AsSpan(72));
        var entryCount = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(80));
        var entrySize = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(84));
        var entryCrc = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(88));
        if (entryCount != EntryCount || entrySize != EntrySize)
            throw new InvalidDataException("Keelson only reads GPT disks with 128 entries of 128 bytes.");

        var entryBytes = SectorIo.Read(disk, entryLba * (ulong)sectorSize, EntryCount * EntrySize);
        if (Crc32.Compute(entryBytes) != entryCrc)
            throw new InvalidDataException("The GPT partition array checksum does not match.");

        var diskId = new Guid(header.AsSpan(56, 16));
        var partitions = new List<GptPartition>();
        for (var index = 0; index < EntryCount; index++)
        {
            var entry = entryBytes.AsSpan(index * EntrySize, EntrySize);
            var type = new Guid(entry[..16]);
            if (type == Guid.Empty)
                continue;
            var nameBytes = entry.Slice(56, 72).ToArray();
            var name = System.Text.Encoding.Unicode.GetString(nameBytes).TrimEnd('\0', ' ');
            partitions.Add(new GptPartition
            {
                TypeId = type,
                UniqueId = new Guid(entry.Slice(16, 16)),
                FirstLba = System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(entry.Slice(32)),
                LastLba = System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(entry.Slice(40)),
                Attributes = System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(entry.Slice(48)),
                Name = name
            });
        }

        uint signature = 0;
        if (primary)
        {
            var mbr = SectorIo.Read(disk, 0, sectorSize);
            signature = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(mbr.AsSpan(0x1B8));
        }

        return new GptDisk
        {
            SectorSize = sectorSize,
            DiskSizeBytes = disk.Length,
            DiskId = diskId,
            MbrSignature = signature,
            Partitions = partitions
        };
    }

    private static byte[] BuildEntryArray(GptDisk gpt)
    {
        var entries = new byte[EntryCount * EntrySize];
        for (var index = 0; index < gpt.Partitions.Count && index < EntryCount; index++)
        {
            var partition = gpt.Partitions[index];
            var entry = entries.AsSpan(index * EntrySize, EntrySize);
            partition.TypeId.TryWriteBytes(entry);
            partition.UniqueId.TryWriteBytes(entry[16..]);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(entry[32..], partition.FirstLba);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(entry[40..], partition.LastLba);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(entry[48..], partition.Attributes);
            var name = partition.Name.Length > 36 ? partition.Name[..36] : partition.Name;
            System.Text.Encoding.Unicode.GetBytes(name).CopyTo(entry[56..]);
        }

        return entries;
    }

    private static byte[] BuildHeader(
        int sectorSize,
        ulong currentLba,
        ulong backupLba,
        ulong firstUsable,
        ulong lastUsable,
        Guid diskId,
        ulong entryLba,
        uint entryCrc)
    {
        var sector = new byte[sectorSize];
        "EFI PART"u8.CopyTo(sector);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(sector.AsSpan(8), 0x0001_0000);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(sector.AsSpan(12), 92);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(sector.AsSpan(24), currentLba);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(sector.AsSpan(32), backupLba);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(sector.AsSpan(40), firstUsable);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(sector.AsSpan(48), lastUsable);
        diskId.TryWriteBytes(sector.AsSpan(56));
        System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(sector.AsSpan(72), entryLba);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(sector.AsSpan(80), EntryCount);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(sector.AsSpan(84), EntrySize);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(sector.AsSpan(88), entryCrc);
        var crc = Crc32.Compute(sector.AsSpan(0, 92));
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(sector.AsSpan(16), crc);
        return sector;
    }

    private static byte[] BuildProtectiveMbr(uint signature, ulong sectorCount, int sectorSize)
    {
        var sector = new byte[sectorSize];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(sector.AsSpan(0x1B8), signature);
        var entry = sector.AsSpan(0x1BE, 16);
        entry[1] = 0x00;
        entry[2] = 0x02;
        entry[3] = 0x00;
        entry[4] = 0xEE;
        entry[5] = 0xFF;
        entry[6] = 0xFF;
        entry[7] = 0xFF;
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(entry[8..], 1);
        var protective = sectorCount > 0 ? sectorCount - 1 : 0;
        var count = protective > uint.MaxValue ? uint.MaxValue : (uint)protective;
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(entry[12..], count);
        sector[0x1FE] = 0x55;
        sector[0x1FF] = 0xAA;
        return sector;
    }

    private static byte[] Fit(byte[] data, int length)
    {
        if (data.Length == length)
            return data;
        var fitted = new byte[length];
        data.AsSpan(0, Math.Min(data.Length, length)).CopyTo(fitted);
        return fitted;
    }
}

/// <summary>
/// In-memory image of DRIVE_LAYOUT_INFORMATION_EX for IOCTL_DISK_SET_DRIVE_LAYOUT_EX.
/// Field offsets follow the 64-bit Windows SDK layout (48-byte header, 144-byte entries).
/// </summary>
public static class DriveLayoutImage
{
    public const int HeaderSize = 48;
    public const int EntrySize = 144;

    public static byte[] Build(GptDisk gpt)
    {
        var count = gpt.Partitions.Count;
        var buffer = new byte[HeaderSize + count * EntrySize];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(0), 1);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(4), count);
        gpt.DiskId.TryWriteBytes(buffer.AsSpan(8));
        var sector = (ulong)gpt.SectorSize;
        var sectors = gpt.DiskSizeBytes / sector;
        var entrySectors = (ulong)GptCodec.EntrySectors(gpt.SectorSize);
        var firstUsable = 2UL + entrySectors;
        var lastUsable = sectors - entrySectors - 2;
        System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(buffer.AsSpan(24), (long)(firstUsable * sector));
        var usableBytes = (lastUsable - firstUsable + 1) * sector;
        System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(buffer.AsSpan(32), (long)usableBytes);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(40), GptCodec.EntryCount);

        for (var index = 0; index < count; index++)
        {
            var partition = gpt.Partitions[index];
            var entry = HeaderSize + index * EntrySize;
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(entry), 1);
            System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(buffer.AsSpan(entry + 8), (long)(partition.FirstLba * sector));
            System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(buffer.AsSpan(entry + 16), (long)partition.LengthBytes(gpt.SectorSize));
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(entry + 24), (uint)(index + 1));
            buffer[entry + 28] = 1;
            partition.TypeId.TryWriteBytes(buffer.AsSpan(entry + 32));
            partition.UniqueId.TryWriteBytes(buffer.AsSpan(entry + 48));
            System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(buffer.AsSpan(entry + 64), partition.Attributes);
            var name = partition.Name.Length > 36 ? partition.Name[..36] : partition.Name;
            System.Text.Encoding.Unicode.GetBytes(name).CopyTo(buffer.AsSpan(entry + 72));
        }

        return buffer;
    }

    public static byte[] CreateDisk(Guid diskId)
    {
        var buffer = new byte[24];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(buffer, 1);
        diskId.TryWriteBytes(buffer.AsSpan(4));
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(20), GptCodec.EntryCount);
        return buffer;
    }
}

public static class GptDiskFactory
{
    public static GptDisk FromPlan(ClonePlan plan)
    {
        var sector = plan.Target.SectorSize;
        return new GptDisk
        {
            SectorSize = sector,
            DiskSizeBytes = plan.Target.SizeBytes,
            DiskId = plan.TargetDiskId,
            MbrSignature = plan.TargetMbrSignature,
            Partitions = plan.Partitions.Select(partition => new GptPartition
            {
                TypeId = partition.TypeId,
                UniqueId = partition.UniqueId,
                FirstLba = partition.TargetOffset / (ulong)sector,
                LastLba = (partition.TargetOffset + partition.TargetLength) / (ulong)sector - 1,
                Attributes = partition.Attributes,
                Name = string.IsNullOrWhiteSpace(partition.Name) ? partition.Role.ToString() : partition.Name
            }).ToArray()
        };
    }
}
