namespace Keelson.Windows;

public interface IMigrationService
{
    MachineSnapshot Scan();
    ulong? TryMeasureAllocatedEnd(DiskInfo disk, PartitionInfo partition);
    OperationResult Clone(CloneRequest request, IProgress<CopyProgress> progress, CancellationToken cancellationToken);
    OperationResult SaveImage(ImageSaveRequest request, IProgress<CopyProgress> progress, CancellationToken cancellationToken);
    ImageMetadata ReadImage(string path);
    OperationResult Restore(RestoreRequest request, IProgress<CopyProgress> progress, CancellationToken cancellationToken);
}

public sealed class WindowsMigrationService : IMigrationService
{
    private readonly WindowsDiskCatalog _catalog = new();
    private readonly IOperationLog _log;
    private readonly IIdSource _ids;

    private int _shadowsCleaned;

    public WindowsMigrationService(IOperationLog log, IIdSource? ids = null)
    {
        _log = log;
        _ids = ids ?? new RandomIds();
    }

    public MachineSnapshot Scan()
    {
        if (Interlocked.Exchange(ref _shadowsCleaned, 1) == 0)
        {
            try
            {
                ShadowJournal.Cleanup(_log);
            }
            catch (Exception ex)
            {
                _log.Warning($"Could not clean up an earlier shadow copy. {ex.Message}");
            }
        }

        return _catalog.Scan();
    }

    public ulong? TryMeasureAllocatedEnd(DiskInfo disk, PartitionInfo partition) => _catalog.TryMeasureAllocatedEnd(partition);

    public ImageMetadata ReadImage(string path) => DiskImage.ReadMetadata(path);

    public OperationResult Clone(CloneRequest request, IProgress<CopyProgress> progress, CancellationToken cancellationToken)
    {
        var machine = Scan();
        var source = RequireMatch(machine, request.SourceNumber, request.SourceSerial, request.SourceSize, "source");
        var target = RequireMatch(machine, request.TargetNumber, request.TargetSerial, request.TargetSize, "target");
        using var sourceDisk = WindowsPhysicalDisk.Open(source.Number, write: false, Array.Empty<string>(), _log);
        using var accessor = new WindowsSourceAccessor(source, sourceDisk, _log, cancellationToken);
        var minimums = Measure(source, accessor);
        var layout = LayoutPlanner.Plan(source, target, _ids, minimums);
        var report = OperationGuard.AssessClone(machine, source, target, request.Confirmation, request.BatteryRiskAccepted, layout, machine.ApplicationDiskNumber);
        if (!report.CanProceed || layout is not LayoutResult.Ok ok)
            throw new OperationRejectedException((report.BlockerSummary().Length > 0 ? report.BlockerSummary() : "The copy cannot start.") + " Nothing was written.");
        LogPlan(ok.Plan);
        var volumes = target.Partitions.Select(partition => partition.VolumePath).Where(path => path is not null).Cast<string>().ToArray();
        using var targetDisk = WindowsPhysicalDisk.Open(target.Number, write: true, volumes, _log);
        if (targetDisk.Length != target.SizeBytes)
            throw new OperationRejectedException($"The target disk size changed (the list said {target.SizeBytes} bytes, Windows now says {targetDisk.Length}). Nothing was written. Refresh the disk list.");
        return new CloneEngine(new WindowsVolumeExtender(_log), new BcdBootRepair(_log), _log)
            .Execute(ok.Plan, targetDisk, accessor, request.Confirmation, progress, cancellationToken);
    }

    public OperationResult SaveImage(ImageSaveRequest request, IProgress<CopyProgress> progress, CancellationToken cancellationToken)
    {
        var machine = Scan();
        var source = RequireMatch(machine, request.SourceNumber, request.SourceSerial, request.SourceSize, "source");
        var report = OperationGuard.AssessImageSave(machine, source, request.FolderPath);
        if (!report.CanProceed)
            throw new OperationRejectedException(report.BlockerSummary());
        var folderName = Sanitize(source.DisplayName);
        var path = Path.Combine(request.FolderPath, $"Keelson-{folderName}-{DateTime.Now:yyyyMMdd-HHmmss}.keelson");
        using var sourceDisk = WindowsPhysicalDisk.Open(source.Number, write: false, Array.Empty<string>(), _log);
        using var accessor = new WindowsSourceAccessor(source, sourceDisk, _log, cancellationToken);
        _log.Info($"Saving an image of disk {source.Number} to {path}.");
        return new ImageEngine(new WindowsVolumeExtender(_log), new BcdBootRepair(_log), _log)
            .Save(source, path, request.Compress, accessor, progress, cancellationToken);
    }

    public OperationResult Restore(RestoreRequest request, IProgress<CopyProgress> progress, CancellationToken cancellationToken)
    {
        var machine = Scan();
        var target = RequireMatch(machine, request.TargetNumber, request.TargetSerial, request.TargetSize, "target");
        ImageMetadata metadata;
        try
        {
            metadata = DiskImage.ReadMetadata(request.ImagePath);
        }
        catch (Exception ex)
        {
            throw new OperationRejectedException($"The image could not be read. {ex.Message} Nothing was written.");
        }

        var imageDisk = OperationGuard.DiskOfPath(machine, request.ImagePath);
        var minimums = metadata.Partitions.ToDictionary(partition => partition.Number, partition => partition.HighestUsedExclusive);
        var layout = LayoutPlanner.Plan(DiskImage.ToSourceDisk(metadata), target, _ids, minimums);
        var forbidden = imageDisk ?? machine.ApplicationDiskNumber;
        var report = OperationGuard.AssessRestore(machine, target, request.Confirmation, request.BatteryRiskAccepted, layout, null, forbidden);
        if (imageDisk is not null && imageDisk == target.Number)
            throw new OperationRejectedException("The image file is stored on the target disk. Choose a different disk. Nothing was written.");
        if (!report.CanProceed || layout is not LayoutResult.Ok ok)
            throw new OperationRejectedException((report.BlockerSummary().Length > 0 ? report.BlockerSummary() : "The restore cannot start.") + " Nothing was written.");
        var volumes = target.Partitions.Select(partition => partition.VolumePath).Where(path => path is not null).Cast<string>().ToArray();
        using var targetDisk = WindowsPhysicalDisk.Open(target.Number, write: true, volumes, _log);
        if (targetDisk.Length != target.SizeBytes)
            throw new OperationRejectedException("The target disk size changed. Nothing was written. Refresh the disk list.");
        return new ImageEngine(new WindowsVolumeExtender(_log), new BcdBootRepair(_log), _log)
            .Restore(request.ImagePath, ok.Plan, targetDisk, request.Confirmation, progress, cancellationToken);
    }

    private Dictionary<int, ulong> Measure(DiskInfo source, WindowsSourceAccessor accessor)
    {
        var minimums = new Dictionary<int, ulong>();
        foreach (var partition in source.Partitions.Where(partition => partition.FileSystem == FileSystemKind.Ntfs))
        {
            try
            {
                var planned = new PlannedPartition
                {
                    SourceNumber = partition.Number,
                    FileSystem = partition.FileSystem,
                    VolumePath = partition.VolumePath,
                    SourceOffset = partition.OffsetBytes,
                    SourceLength = partition.LengthBytes,
                    Name = partition.Name
                };
                var bitmap = accessor.ReadBitmap(planned);
                if (bitmap is null)
                    continue;
                using var volume = accessor.Open(planned);
                var boot = NtfsBootSector.Parse(SectorIo.Read(volume, 0, 512));
                if (!boot.IsValid || boot.BytesPerCluster == 0)
                    continue;
                var clusters = Math.Min(partition.LengthBytes, boot.VolumeLengthBytes) / (ulong)boot.BytesPerCluster;
                minimums[partition.Number] = ClusterMap.AllocatedEnd(bitmap, boot.BytesPerCluster, clusters);
            }
            catch (Exception ex)
            {
                _log.Warning($"Could not measure used clusters on {partition.Name}. {ex.Message}");
            }
        }

        return minimums;
    }

    private void LogPlan(ClonePlan plan)
    {
        foreach (var partition in plan.Partitions)
            _log.Info($"{partition.Name}: {partition.SourceLength} bytes at {partition.SourceOffset} -> {partition.TargetLength} bytes at {partition.TargetOffset}.");
    }

    private static DiskInfo RequireMatch(MachineSnapshot machine, int number, string serial, ulong size, string role)
    {
        var disk = machine.Disks.FirstOrDefault(item => item.Number == number)
            ?? throw new OperationRejectedException($"The {role} disk is no longer connected. Nothing was written. Refresh the disk list.");
        if (disk.SizeBytes != size || !string.Equals(disk.Serial?.Trim() ?? "", serial?.Trim() ?? "", StringComparison.OrdinalIgnoreCase))
            throw new OperationRejectedException($"The {role} disk changed after the preview. Nothing was written. Refresh the disk list and review it again.");
        return disk;
    }

    private static string Sanitize(string model)
    {
        var cleaned = new string(model.Select(character => Path.GetInvalidFileNameChars().Contains(character) ? '-' : character).ToArray()).Trim();
        return string.IsNullOrWhiteSpace(cleaned) ? "disk" : cleaned;
    }
}
