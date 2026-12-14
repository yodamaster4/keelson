using System.Buffers.Binary;

namespace Keelson.Tests;

public sealed class SequenceIds : IIdSource
{
    private int _next = 1;
    public Guid NewGuid()
    {
        var bytes = new byte[16];
        BinaryPrimitives.WriteInt32LittleEndian(bytes, _next++);
        return new Guid(bytes);
    }

    public uint NewSignature() => 0xA1B2C3D4;
}

public sealed class MemoryLog : IOperationLog
{
    public string FilePath { get; } = "memory.log";
    public List<string> Lines { get; } = new();
    public void Info(string message) => Lines.Add(message);
    public void Warning(string message) => Lines.Add("WARN " + message);
    public void Error(string message, Exception? exception = null) => Lines.Add("ERR " + message);
}

public sealed class RecordingExtender : INtfsExtender
{
    public List<(int Disk, ulong Offset, ulong Length)> Calls { get; } = new();
    public void Extend(int diskNumber, ulong partitionOffset, ulong newLengthBytes, CancellationToken cancellationToken) =>
        Calls.Add((diskNumber, partitionOffset, newLengthBytes));
}

public sealed class RecordingBoot : IBootRepair
{
    public List<(int Disk, ulong Windows, ulong Efi)> Calls { get; } = new();
    public void RebuildUefi(int diskNumber, ulong windowsOffset, ulong efiOffset, CancellationToken cancellationToken) =>
        Calls.Add((diskNumber, windowsOffset, efiOffset));
}

public sealed class ScriptedVolumes : ISourceVolumeAccessor
{
    public required BlockDevice Disk { get; init; }
    public Dictionary<int, byte[]?> Bitmaps { get; } = new();
    public HashSet<int> Shadowed { get; } = new();

    public BlockDevice Open(PlannedPartition partition) => new WindowDevice(Disk, partition.SourceOffset, partition.SourceLength);

    public byte[]? ReadBitmap(PlannedPartition partition) =>
        Bitmaps.TryGetValue(partition.SourceNumber, out var bitmap) ? bitmap : null;

    public bool WasShadowed(PlannedPartition partition) => Shadowed.Contains(partition.SourceNumber);

    public void Dispose()
    {
    }
}

public sealed class ThrowingDisk : MemoryBlockDevice
{
    public ThrowingDisk(ulong length) : base(512, length, 0xA5) { }
    public override void Write(ulong offset, ReadOnlySpan<byte> source) =>
        throw new IOException("The device is not ready.");
}

public static class Fixtures
{
    public const int Mb = 1024 * 1024;

    public static DiskInfo LaptopSource(bool system = true) => new()
    {
        Number = 1,
        Model = "Harbor NVMe 512",
        Serial = "SRC123",
        SizeBytes = 40UL * Mb,
        SectorSize = 512,
        Bus = BusKind.Nvme,
        PartitionTable = PartitionTableKind.Gpt,
        IsSystemDisk = system,
        GptDiskId = Guid.Parse("11111111-1111-1111-1111-111111111111"),
        Partitions = new[]
        {
            Partition(1, 1UL * Mb, 8UL * Mb, PartitionRole.EfiSystem, FileSystemKind.Fat32, GptTypes.EfiSystem),
            Partition(2, 9UL * Mb, 1UL * Mb, PartitionRole.MicrosoftReserved, FileSystemKind.Raw, GptTypes.MicrosoftReserved),
            Partition(3, 10UL * Mb, 20UL * Mb, PartitionRole.Windows, FileSystemKind.Ntfs, GptTypes.BasicData, windows: true, volume: 20UL * Mb, free: 10UL * Mb, letter: "C"),
            Partition(4, 30UL * Mb, 8UL * Mb, PartitionRole.Recovery, FileSystemKind.Ntfs, GptTypes.WindowsRecovery, letter: null)
        }
    };

    public static DiskInfo TargetDisk(int sizeMb, int number = 2, bool system = false) => new()
    {
        Number = number,
        Model = "Field SSD",
        Serial = "TGT456",
        SizeBytes = (ulong)sizeMb * Mb,
        SectorSize = 512,
        Bus = BusKind.Usb,
        PartitionTable = PartitionTableKind.Raw,
        IsSystemDisk = system,
        Partitions = Array.Empty<PartitionInfo>()
    };

    public static PartitionInfo Partition(
        int number,
        ulong offset,
        ulong length,
        PartitionRole role,
        FileSystemKind fileSystem,
        Guid type,
        bool windows = false,
        ulong? volume = null,
        ulong? free = null,
        string? letter = null) => new()
    {
        Number = number,
        OffsetBytes = offset,
        LengthBytes = length,
        Role = role,
        FileSystem = fileSystem,
        TypeId = type,
        UniqueId = new Guid($"00000000-0000-0000-0000-{number:x12}"),
        Name = role.ToString(),
        ContainsWindows = windows,
        IsRunningSystemVolume = windows,
        VolumeBytes = volume,
        FreeBytes = free,
        DriveLetter = letter,
        VolumePath = letter is null ? null : $@"\\?\Volume{{{number:D}}}\",
        BitLocker = BitLockerStatus.NotEncrypted
    };

    public static MachineSnapshot Machine(params DiskInfo[] disks) => new()
    {
        Disks = disks,
        SystemDiskNumber = disks.FirstOrDefault(disk => disk.IsSystemDisk)?.Number,
        OnAcPower = true
    };

    public static void Fill(MemoryBlockDevice disk, ulong offset, ulong length, byte value)
    {
        var buffer = new byte[Mb];
        Array.Fill(buffer, value);
        var done = 0UL;
        while (done < length)
        {
            var chunk = (int)Math.Min((ulong)buffer.Length, length - done);
            disk.Write(offset + done, buffer.AsSpan(0, chunk));
            done += (ulong)chunk;
        }
    }

    public static byte[] Bitmap(int clusters, params int[] used)
    {
        var bytes = new byte[(clusters + 7) / 8];
        foreach (var cluster in used)
            bytes[cluster / 8] |= (byte)(1 << (cluster % 8));
        return bytes;
    }

    public static byte[] ObjectRecord(Guid id)
    {
        const int size = 1024;
        var logical = new byte[size];
        logical[0] = (byte)'F';
        logical[1] = (byte)'I';
        logical[2] = (byte)'L';
        logical[3] = (byte)'E';
        const ushort usaOffset = 0x28;
        const ushort usaCount = 3;
        BinaryPrimitives.WriteUInt16LittleEndian(logical.AsSpan(4), usaOffset);
        BinaryPrimitives.WriteUInt16LittleEndian(logical.AsSpan(6), usaCount);
        BinaryPrimitives.WriteUInt16LittleEndian(logical.AsSpan(0x10), 1);
        var start = (usaOffset + usaCount * 2 + 7) & ~7;
        BinaryPrimitives.WriteUInt16LittleEndian(logical.AsSpan(0x14), (ushort)start);
        BinaryPrimitives.WriteUInt32LittleEndian(logical.AsSpan(start), NtfsIdentity.ObjectIdAttribute);
        BinaryPrimitives.WriteUInt32LittleEndian(logical.AsSpan(start + 4), 0x28);
        BinaryPrimitives.WriteUInt32LittleEndian(logical.AsSpan(start + 0x10), 16);
        BinaryPrimitives.WriteUInt16LittleEndian(logical.AsSpan(start + 0x14), 0x18);
        id.TryWriteBytes(logical.AsSpan(start + 0x18));
        BinaryPrimitives.WriteUInt32LittleEndian(logical.AsSpan(start + 0x28), 0xFFFF_FFFF);
        return WithFixups(logical);
    }

    public static byte[] DataRecord(long lcn, ulong clusters, int clusterSize, ulong dataSize)
    {
        const int size = 1024;
        var logical = new byte[size];
        logical[0] = (byte)'F';
        logical[1] = (byte)'I';
        logical[2] = (byte)'L';
        logical[3] = (byte)'E';
        const ushort usaOffset = 0x28;
        const ushort usaCount = 3;
        BinaryPrimitives.WriteUInt16LittleEndian(logical.AsSpan(4), usaOffset);
        BinaryPrimitives.WriteUInt16LittleEndian(logical.AsSpan(6), usaCount);
        var start = (usaOffset + usaCount * 2 + 7) & ~7;
        BinaryPrimitives.WriteUInt16LittleEndian(logical.AsSpan(0x14), (ushort)start);
        BinaryPrimitives.WriteUInt32LittleEndian(logical.AsSpan(start), 0x80);
        const int attrLength = 0x50;
        BinaryPrimitives.WriteUInt32LittleEndian(logical.AsSpan(start + 4), attrLength);
        logical[start + 8] = 1;
        BinaryPrimitives.WriteUInt64LittleEndian(logical.AsSpan(start + 0x10), 0);
        BinaryPrimitives.WriteUInt64LittleEndian(logical.AsSpan(start + 0x18), clusters - 1);
        BinaryPrimitives.WriteUInt16LittleEndian(logical.AsSpan(start + 0x20), 0x40);
        BinaryPrimitives.WriteUInt64LittleEndian(logical.AsSpan(start + 0x28), clusters * (ulong)clusterSize);
        BinaryPrimitives.WriteUInt64LittleEndian(logical.AsSpan(start + 0x30), dataSize);
        BinaryPrimitives.WriteUInt64LittleEndian(logical.AsSpan(start + 0x38), dataSize);
        logical[start + 0x40] = 0x44;
        BinaryPrimitives.WriteUInt32LittleEndian(logical.AsSpan(start + 0x41), (uint)clusters);
        BinaryPrimitives.WriteInt32LittleEndian(logical.AsSpan(start + 0x45), (int)lcn);
        logical[start + 0x49] = 0;
        BinaryPrimitives.WriteUInt32LittleEndian(logical.AsSpan(start + attrLength), 0xFFFF_FFFF);
        return WithFixups(logical);
    }

    public static byte[] WithFixups(byte[] logical)
    {
        var onDisk = (byte[])logical.Clone();
        var usaOffset = BinaryPrimitives.ReadUInt16LittleEndian(onDisk.AsSpan(4));
        var usaCount = BinaryPrimitives.ReadUInt16LittleEndian(onDisk.AsSpan(6));
        BinaryPrimitives.WriteUInt16LittleEndian(onDisk.AsSpan(usaOffset), 1);
        for (var sector = 1; sector < usaCount; sector++)
        {
            var end = sector * 512 - 2;
            var original = BinaryPrimitives.ReadUInt16LittleEndian(onDisk.AsSpan(end));
            BinaryPrimitives.WriteUInt16LittleEndian(onDisk.AsSpan(usaOffset + sector * 2), original);
            BinaryPrimitives.WriteUInt16LittleEndian(onDisk.AsSpan(end), 1);
        }

        return onDisk;
    }
}
