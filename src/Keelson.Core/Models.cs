namespace Keelson;

public enum BusKind
{
    Unknown,
    Nvme,
    Sata,
    Ata,
    Usb,
    Scsi,
    Sas,
    Raid,
    Virtual,
    StorageSpaces,
    Sd,
    Other
}

public enum PartitionTableKind
{
    Unknown,
    Mbr,
    Gpt,
    Raw
}

public enum FileSystemKind
{
    Unknown,
    Ntfs,
    Fat32,
    Fat16,
    ExFat,
    Refs,
    Raw
}

public enum PartitionRole
{
    Unknown,
    EfiSystem,
    MicrosoftReserved,
    Windows,
    Recovery,
    Data
}

public enum BitLockerStatus
{
    /// <summary>No encryptable volume, or Windows reported the volume fully decrypted.</summary>
    NotEncrypted,
    Encrypted,
    EncryptionInProgress,
    DecryptionInProgress,
    /// <summary>The probe failed. Keelson treats this as unsafe for a volume it cannot classify.</summary>
    Unknown
}

public enum Severity
{
    Info,
    Warning,
    Blocker
}

public sealed record PartitionInfo
{
    public int Number { get; init; }
    public ulong OffsetBytes { get; init; }
    public ulong LengthBytes { get; init; }
    public Guid TypeId { get; init; }
    public Guid UniqueId { get; init; }
    public ulong Attributes { get; init; }
    public string Name { get; init; } = "";
    public string? DriveLetter { get; init; }
    public string? VolumePath { get; init; }
    public FileSystemKind FileSystem { get; init; }
    public string? Label { get; init; }
    public ulong? VolumeBytes { get; init; }
    public ulong? FreeBytes { get; init; }
    public bool ContainsWindows { get; init; }
    public bool IsRunningSystemVolume { get; init; }
    public BitLockerStatus BitLocker { get; init; }
    public PartitionRole Role { get; init; }
}

public sealed record DiskInfo
{
    public int Number { get; init; }
    public string DevicePath { get; init; } = "";
    public string Model { get; init; } = "";
    public string Serial { get; init; } = "";
    public string Location { get; init; } = "";
    public ulong SizeBytes { get; init; }
    public int SectorSize { get; init; } = 512;
    public BusKind Bus { get; init; }
    public PartitionTableKind PartitionTable { get; init; }
    public bool IsSystemDisk { get; init; }
    public bool IsRemovable { get; init; }
    public bool IsOffline { get; init; }
    public bool IsReadOnly { get; init; }
    public Guid? GptDiskId { get; init; }
    public string Problem { get; init; } = "";
    public IReadOnlyList<PartitionInfo> Partitions { get; init; } = Array.Empty<PartitionInfo>();

    public string DisplayName =>
        string.IsNullOrWhiteSpace(Model) ? $"Disk {Number}" : Model.Trim();
}

public sealed record MachineSnapshot
{
    public required IReadOnlyList<DiskInfo> Disks { get; init; }
    public int? SystemDiskNumber { get; init; }
    public int? ApplicationDiskNumber { get; init; }
    public bool HasBattery { get; init; }
    public bool OnAcPower { get; init; }
    public bool FastStartupEnabled { get; init; }
    public string Notice { get; init; } = "";
}

public sealed record PreflightItem(Severity Severity, string Text);

public sealed record PreflightReport(IReadOnlyList<PreflightItem> Items)
{
    public static PreflightReport Empty { get; } = new(Array.Empty<PreflightItem>());

    public bool CanProceed => Items.All(item => item.Severity != Severity.Blocker);

    public string BlockerSummary()
    {
        var blockers = Items.Where(item => item.Severity == Severity.Blocker).Select(item => item.Text).ToArray();
        return blockers.Length == 0 ? "" : string.Join(" ", blockers);
    }
}

public sealed record PlannedPartition
{
    public int SourceNumber { get; init; }
    public PartitionRole Role { get; init; }
    public Guid TypeId { get; init; }
    public Guid UniqueId { get; init; }
    public ulong Attributes { get; init; }
    public string Name { get; init; } = "";
    public ulong SourceOffset { get; init; }
    public ulong SourceLength { get; init; }
    public ulong TargetOffset { get; init; }
    public ulong TargetLength { get; init; }
    public FileSystemKind FileSystem { get; init; }
    public bool ContainsWindows { get; init; }
    public bool UsedClustersOnly { get; init; }
    public string? VolumePath { get; init; }
    public string? DriveLetter { get; init; }
    public ulong? VolumeBytes { get; init; }
    public ulong? FreeBytes { get; init; }
}

public sealed record ClonePlan
{
    public required DiskInfo Source { get; init; }
    public required DiskInfo Target { get; init; }
    public required Guid TargetDiskId { get; init; }
    public required uint TargetMbrSignature { get; init; }
    public required IReadOnlyList<PlannedPartition> Partitions { get; init; }
    public PlannedPartition? WindowsPartition { get; init; }
    public PlannedPartition? EfiPartition { get; init; }
    public PlannedPartition? FlexPartition { get; init; }
    public bool GrowsFlex { get; init; }
    public bool ShrinksFlex { get; init; }
}

public abstract record LayoutResult
{
    public sealed record Ok(ClonePlan Plan) : LayoutResult;
    public sealed record No(string Reason) : LayoutResult;
}

public sealed record CopyProgress(
    string Phase,
    double Fraction,
    ulong BytesDone,
    ulong BytesTotal,
    double? BytesPerSecond,
    TimeSpan? Remaining);

public sealed record OperationResult(
    bool Success,
    bool CompletedWithWarnings,
    string Summary,
    string LogPath,
    IReadOnlyList<string> Warnings);

public sealed record CloneRequest(
    int SourceNumber,
    string SourceSerial,
    ulong SourceSize,
    int TargetNumber,
    string TargetSerial,
    ulong TargetSize,
    string Confirmation,
    bool BatteryRiskAccepted);

public sealed record ImageSaveRequest(
    int SourceNumber,
    string SourceSerial,
    ulong SourceSize,
    string FolderPath,
    bool Compress);

public sealed record RestoreRequest(
    string ImagePath,
    int TargetNumber,
    string TargetSerial,
    ulong TargetSize,
    string Confirmation,
    bool BatteryRiskAccepted);

public interface IIdSource
{
    Guid NewGuid();
    uint NewSignature();
}

public sealed class RandomIds : IIdSource
{
    public Guid NewGuid() => Guid.NewGuid();

    public uint NewSignature()
    {
        Span<byte> bytes = stackalloc byte[4];
        System.Security.Cryptography.RandomNumberGenerator.Fill(bytes);
        var value = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(bytes);
        return value == 0 ? 1u : value;
    }
}

public static class Human
{
    public static string Bytes(ulong value)
    {
        string[] units = ["bytes", "KB", "MB", "GB", "TB", "PB"];
        double amount = value;
        var unit = 0;
        while (amount >= 1000 && unit < units.Length - 1)
        {
            amount /= 1000;
            unit++;
        }

        return unit == 0 ? $"{value} bytes" : $"{amount:0.##} {units[unit]}";
    }

    public static string Speed(double bytesPerSecond)
    {
        if (bytesPerSecond < 1)
            return "0 MB/s";
        return $"{Bytes((ulong)bytesPerSecond)}/s";
    }

    public static string Duration(TimeSpan? remaining)
    {
        if (remaining is null)
            return "calculating";
        var time = remaining.Value;
        if (time.TotalSeconds < 2)
            return "under a second";
        if (time.TotalMinutes < 1)
            return $"{Math.Ceiling(time.TotalSeconds)} sec";
        if (time.TotalHours < 1)
            return $"{(int)time.TotalMinutes} min {time.Seconds:00} sec";
        return $"{(int)time.TotalHours} hr {time.Minutes:00} min";
    }
}

public class KeelsonException : Exception
{
    protected KeelsonException(string message) : base(message) { }
    protected KeelsonException(string message, Exception inner) : base(message, inner) { }
}

/// <summary>The operation stopped before the target disk was changed.</summary>
public sealed class OperationRejectedException : KeelsonException
{
    public OperationRejectedException(string message) : base(message) { }
}

/// <summary>A read or write failed, or a later step failed after the target may already have changed.</summary>
public sealed class DiskIoException : KeelsonException
{
    public DiskIoException(string message, string phase, string logPath, bool targetWasModified, Exception? inner = null)
        : base(message, inner ?? new InvalidOperationException(message))
    {
        Phase = phase;
        LogPath = logPath;
        TargetWasModified = targetWasModified;
    }

    public string Phase { get; }
    public string LogPath { get; }
    public bool TargetWasModified { get; }
}

public sealed class CopyCancelledException : OperationCanceledException
{
    public CopyCancelledException(string message, bool targetWasModified, string logPath, CancellationToken token)
        : base(message, token)
    {
        TargetWasModified = targetWasModified;
        LogPath = logPath;
    }

    public bool TargetWasModified { get; }
    public string LogPath { get; }
}

public sealed class ImageFormatException : KeelsonException
{
    public ImageFormatException(string message) : base(message) { }
}
