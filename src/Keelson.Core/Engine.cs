namespace Keelson;

public static class RangeCopier
{
    public static void Copy(
        BlockDevice source,
        ulong sourceOffset,
        BlockDevice target,
        ulong targetOffset,
        ulong length,
        byte[] buffer,
        CancellationToken cancellationToken,
        Action<ulong>? onBytes)
    {
        ulong done = 0;
        while (done < length)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var chunk = (int)Math.Min((ulong)buffer.Length, length - done);
            source.Read(sourceOffset + done, buffer.AsSpan(0, chunk));
            target.Write(targetOffset + done, buffer.AsSpan(0, chunk));
            done += (ulong)chunk;
            onBytes?.Invoke((ulong)chunk);
        }
    }
}

public static class NtfsPatcher
{
    public static void Apply(
        BlockDevice target,
        PlannedPartition partition,
        NtfsBootSector boot,
        ulong filesystemBytes,
        byte[]? patchedBitmapRecord,
        ulong bitmapRecordVolumeOffset,
        IOperationLog log,
        ICollection<string> warnings)
    {
        var serial = NtfsIdentity.NewSerial();
        var patched = boot.WithVolumeSerial(serial);
        if (filesystemBytes < boot.VolumeLengthBytes)
        {
            var sectors = filesystemBytes / patched.BytesPerSector;
            patched = patched.WithTotalSectors(sectors);
        }

        SectorIo.Write(target, partition.TargetOffset, patched.Bytes);
        if (filesystemBytes >= (ulong)patched.BytesPerSector)
        {
            var backup = partition.TargetOffset + filesystemBytes - (ulong)patched.BytesPerSector;
            SectorIo.Write(target, backup, patched.Bytes);
        }

        log.Info($"{partition.Name}: new NTFS volume serial {serial:X16}.");

        if (patchedBitmapRecord is { Length: > 0 })
        {
            SectorIo.Write(target, partition.TargetOffset + bitmapRecordVolumeOffset, patchedBitmapRecord);
            log.Info($"{partition.Name}: updated the NTFS allocation bitmap size for the smaller volume.");
        }

        TryPatchObjectId(target, partition, boot, log, warnings);
    }

    private static void TryPatchObjectId(BlockDevice target, PlannedPartition partition, NtfsBootSector boot, IOperationLog log, ICollection<string> warnings)
    {
        try
        {
            var recordSize = boot.FileRecordSize;
            if (recordSize is < 512 or > 65536)
                return;
            var offset = partition.TargetOffset + boot.MftLcn * (ulong)boot.BytesPerCluster + (ulong)(3 * recordSize);
            if (offset + (ulong)recordSize > partition.TargetOffset + partition.TargetLength)
                return;
            var bytes = SectorIo.Read(target, offset, recordSize);
            if (!NtfsFileRecord.TryParse(bytes, out var record, out _))
            {
                warnings.Add($"{partition.Name}: the NTFS object id was left unchanged because its file record could not be read. The volume serial number was still changed.");
                return;
            }

            var id = NtfsIdentity.NewObjectId();
            if (!record.TryReplaceResident(NtfsIdentity.ObjectIdAttribute, id))
            {
                log.Info($"{partition.Name}: no resident NTFS object id to replace.");
                return;
            }

            SectorIo.Write(target, offset, record.ToOnDisk());
            log.Info($"{partition.Name}: assigned a new NTFS object id.");
        }
        catch (Exception ex)
        {
            warnings.Add($"{partition.Name}: the NTFS object id was left unchanged ({ex.Message}). The volume serial number was still changed.");
        }
    }
}

public sealed class CloneEngine
{
    private readonly INtfsExtender _extender;
    private readonly IBootRepair _bootRepair;
    private readonly IOperationLog _log;

    public CloneEngine(INtfsExtender extender, IBootRepair bootRepair, IOperationLog log)
    {
        _extender = extender;
        _bootRepair = bootRepair;
        _log = log;
    }

    public OperationResult Execute(
        ClonePlan plan,
        BlockDevice target,
        ISourceVolumeAccessor volumes,
        string confirmation,
        IProgress<CopyProgress>? progress,
        CancellationToken cancellationToken)
    {
        if (!string.Equals(confirmation, OperationGuard.ErasePhrase, StringComparison.Ordinal))
            throw new OperationRejectedException("Type ERASE to confirm the target disk will be erased. Nothing was written.");
        if (plan.Source.Number == plan.Target.Number)
            throw new OperationRejectedException("Source and target are the same disk. Nothing was written.");
        if (plan.Target.IsSystemDisk)
            throw new OperationRejectedException("The target is the disk Windows is running from. Nothing was written.");
        if (plan.Source.IsSystemDisk && plan.WindowsPartition is null)
            throw new OperationRejectedException("Keelson could not find the Windows installation on the disk Windows is running from, so it will not copy a disk whose boot files cannot be rebuilt. Nothing was written.");

        _log.Info($"Clone disk {plan.Source.Number} ({plan.Source.DisplayName}, {plan.Source.SizeBytes} bytes) to disk {plan.Target.Number} ({plan.Target.DisplayName}, {plan.Target.SizeBytes} bytes).");
        _log.Info($"Target disk id {plan.TargetDiskId}, MBR signature {plan.TargetMbrSignature:X8}.");

        List<PartitionJob> jobs;
        try
        {
            jobs = Prepare(plan, volumes, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw new CopyCancelledException(CancelText(target), target.DestructiveWritesStarted, _log.FilePath, cancellationToken);
        }

        var total = jobs.Aggregate(0UL, (sum, job) => sum + job.BytesToCopy);
        var buffer = new byte[4 * 1024 * 1024];
        var warnings = new List<string>();
        var phase = "Preparing the target disk";
        Report(progress, phase, 0.02, 0, total, null);
        var copied = 0UL;
        var started = System.Diagnostics.Stopwatch.StartNew();

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            phase = "Writing the partition table";
            var gpt = GptDiskFactory.FromPlan(plan);
            target.BeginCloneWrites(gpt, cancellationToken);
            _log.Info("Partition table written. Further writes go to the target disk.");

            phase = "Copying partitions";
            foreach (var job in jobs)
            {
                cancellationToken.ThrowIfCancellationRequested();
                phase = $"Copying {job.Partition.Name}";
                _log.Info($"{phase}: {Human.Bytes(job.BytesToCopy)} from {job.Runs.Count} range(s). Shadow copy: {job.Shadowed}.");
                using var source = volumes.Open(job.Partition);
                foreach (var (offset, length) in job.Runs)
                {
                    RangeCopier.Copy(
                        source,
                        offset,
                        target,
                        job.Partition.TargetOffset + offset,
                        length,
                        buffer,
                        cancellationToken,
                        bytes =>
                        {
                            copied += bytes;
                            Report(progress, phase, CopyFraction(copied, total), copied, total, started);
                        });
                }

                if (job.Boot is not null)
                    NtfsPatcher.Apply(target, job.Partition, job.Boot, job.FilesystemBytes, job.PatchedBitmap, job.BitmapVolumeOffset, _log, warnings);
            }

            phase = "Bringing the target disk online";
        }
        catch (OperationRejectedException)
        {
            throw;
        }
        catch (CopyCancelledException)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            _log.Warning("The copy was cancelled.");
            throw new CopyCancelledException(CancelText(target), target.DestructiveWritesStarted, _log.FilePath, cancellationToken);
        }
        catch (Exception ex) when (ex is not DiskIoException)
        {
            _log.Error($"Failed during {phase}.", ex);
            throw Wrap(ex, phase, target.DestructiveWritesStarted);
        }
        finally
        {
            try
            {
                target.EndCloneWrites();
            }
            catch (Exception ex)
            {
                _log.Error("Could not bring the target disk back online.", ex);
                warnings.Add("Keelson could not bring the target disk back online. In Disk Management, set the disk to Online before using it.");
            }
        }

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (plan.GrowsFlex && plan.FlexPartition is { } flex)
            {
                phase = "Extending the filesystem";
                Report(progress, phase, 0.94, copied, total, started);
                try
                {
                    _extender.Extend(plan.Target.Number, flex.TargetOffset, flex.TargetLength, cancellationToken);
                    _log.Info($"Extended {flex.Name} to {Human.Bytes(flex.TargetLength)}.");
                }
                catch (Exception ex)
                {
                    var warning = $"The files were copied, but {flex.Name} was not extended ({ex.Message}). It should still boot and will show the old capacity until you extend it in Disk Management.";
                    warnings.Add(warning);
                    _log.Warning(warning);
                }
            }

            if (plan.WindowsPartition is { } windows && plan.EfiPartition is { } efi)
            {
                phase = "Rebuilding boot files";
                Report(progress, phase, 0.97, copied, total, started);
                _bootRepair.RebuildUefi(plan.Target.Number, windows.TargetOffset, efi.TargetOffset, cancellationToken);
                _log.Info("bcdboot rebuilt the UEFI boot files.");
            }
            else if (plan.WindowsPartition is null)
            {
                warnings.Add("No Windows installation was found, so boot files were not rebuilt.");
            }
            else
            {
                warnings.Add("There is no EFI system partition, so boot files were not rebuilt.");
            }
        }
        catch (OperationCanceledException)
        {
            _log.Warning("Cancelled after the partition data was copied.");
            throw new CopyCancelledException(CancelText(target), true, _log.FilePath, cancellationToken);
        }
        catch (DiskIoException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _log.Error($"Failed during {phase}.", ex);
            throw Wrap(ex, phase, targetWasModified: true);
        }

        Report(progress, "Finished", 1, total, total, started);
        var summary = warnings.Count == 0
            ? $"Copied {plan.Source.DisplayName} onto {plan.Target.DisplayName}. Shut down, then boot from the new disk alone."
            : $"Copied {plan.Source.DisplayName} onto {plan.Target.DisplayName} with warnings. Read them before you boot the new disk.";
        _log.Info(summary);
        return new OperationResult(true, warnings.Count > 0, summary, _log.FilePath, warnings);
    }

    private List<PartitionJob> Prepare(ClonePlan plan, ISourceVolumeAccessor volumes, CancellationToken cancellationToken)
    {
        var jobs = new List<PartitionJob>();
        foreach (var partition in plan.Partitions)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!partition.UsedClustersOnly)
            {
                if (partition.TargetLength < partition.SourceLength)
                    throw new OperationRejectedException($"{partition.Name} does not fit on the target. Nothing was written.");
                jobs.Add(new PartitionJob(partition, new[] { (0UL, partition.SourceLength) }, partition.SourceLength, null, partition.SourceLength, null, 0, volumes.WasShadowed(partition)));
                continue;
            }

            var shadowed = volumes.WasShadowed(partition);
            if (partition.ContainsWindows && !shadowed)
                throw new OperationRejectedException("Keelson could not take a shadow copy of the running Windows volume, so the clone was not started and the target was not changed. Close programs that are using the disk and try again.");

            using var source = volumes.Open(partition);
            var bootBytes = SectorIo.Read(source, 0, Math.Min(512, (int)Math.Min(source.Length, 512)));
            var boot = bootBytes.Length >= 512 ? NtfsBootSector.Parse(bootBytes) : null;
            if (boot is null || !boot.IsValid)
            {
                if (partition.TargetLength < partition.SourceLength)
                    throw new OperationRejectedException($"{partition.Name} looks like NTFS but its boot sector is not readable, so Keelson will not shrink it. Nothing was written.");
                _log.Warning($"{partition.Name} has no readable NTFS boot sector. It will be copied in full.");
                jobs.Add(new PartitionJob(partition, new[] { (0UL, partition.SourceLength) }, partition.SourceLength, null, partition.SourceLength, null, 0, shadowed));
                continue;
            }

            var filesystem = Math.Min(boot.VolumeLengthBytes, partition.SourceLength);
            byte[]? patchedBitmap = null;
            ulong bitmapOffset = 0;
            if (partition.TargetLength < filesystem)
            {
                var clusters = partition.TargetLength / (ulong)boot.BytesPerCluster;
                filesystem = clusters * (ulong)boot.BytesPerCluster;
                if (filesystem == 0)
                    throw new OperationRejectedException($"{partition.Name} would shrink to nothing. Nothing was written.");
                var bitmap = volumes.ReadBitmap(partition) ?? throw new OperationRejectedException($"Keelson could not read the NTFS allocation bitmap for {partition.Name}, so it will not shrink that partition. Nothing was written.");
                var recordSize = boot.FileRecordSize;
                if (recordSize is < 512 or > 65536)
                    throw new OperationRejectedException($"{partition.Name} has an NTFS file-record size Keelson does not understand. Nothing was written.");
                var headBytes = recordSize * 8;
                var mftOffset = boot.MftLcn * (ulong)boot.BytesPerCluster;
                if (mftOffset + (ulong)headBytes > boot.VolumeLengthBytes)
                    throw new OperationRejectedException($"The NTFS metadata for {partition.Name} does not fit in a shrink Keelson can check. Nothing was written.");
                var head = SectorIo.Read(source, mftOffset, headBytes);
                var verdict = NtfsShrink.Check(boot, bitmap, filesystem, head);
                if (!verdict.IsSafe)
                    throw new OperationRejectedException(verdict.Reason);
                patchedBitmap = verdict.PatchedBitmapRecord;
                bitmapOffset = mftOffset + verdict.BitmapRecordOffset;
                filesystem = verdict.FilesystemBytes;
            }

            byte[]? bitmapForRuns = null;
            try
            {
                bitmapForRuns = volumes.ReadBitmap(partition);
            }
            catch (Exception ex)
            {
                if (partition.ContainsWindows || filesystem < boot.VolumeLengthBytes)
                    throw new OperationRejectedException($"Keelson could not read the allocation bitmap for {partition.Name} ({ex.Message}). Nothing was written.");
                _log.Warning($"{partition.Name}: allocation bitmap was not readable ({ex.Message}). The partition will be copied in full.");
            }

            List<(ulong Offset, ulong Length)> runs;
            if (bitmapForRuns is null)
            {
                if (filesystem < partition.SourceLength && filesystem < boot.VolumeLengthBytes)
                    throw new OperationRejectedException($"Keelson could not read the allocation bitmap for {partition.Name}. Nothing was written.");
                runs = new List<(ulong, ulong)> { (0, AlignCopy(partition.SourceLength, boot.BytesPerSector)) };
                filesystem = partition.SourceLength;
            }
            else
            {
                var clusters = filesystem / (ulong)boot.BytesPerCluster;
                runs = ClusterMap.UsedRuns(bitmapForRuns, boot.BytesPerCluster, clusters);
                var head = Math.Min(filesystem, 8192UL);
                if (head > 0)
                    runs.Add((0, head));
                var mft = boot.MftLcn * (ulong)boot.BytesPerCluster;
                if (mft < filesystem)
                {
                    var mftBytes = Math.Min(filesystem - mft, (ulong)boot.FileRecordSize * 16);
                    runs.Add((mft, mftBytes));
                }

                runs = ClusterMap.Merge(runs);
            }

            if (!shadowed && partition.FileSystem == FileSystemKind.Ntfs && !partition.ContainsWindows)
                _log.Warning($"{partition.Name} was copied without a shadow copy. It was not the running Windows volume.");

            var bytes = runs.Aggregate(0UL, (sum, run) => sum + run.Length);
            jobs.Add(new PartitionJob(partition, runs, bytes, boot, filesystem, patchedBitmap, bitmapOffset, shadowed));
        }

        return jobs;
    }

    private DiskIoException Wrap(Exception ex, string phase, bool targetWasModified)
    {
        var changed = targetWasModified
            ? "The target disk was already being written, so it is incomplete and is not safe to boot. You can run the copy again; that erases the target and starts over."
            : "Nothing on the target was changed.";
        var disconnected = ex is IOException
            ? "The disk could not be read or written. It may have been disconnected or is in use."
            : "The copy stopped because of an unexpected error.";
        return new DiskIoException(
            $"{disconnected} This happened during {phase}. {ex.Message} {changed} The log is {_log.FilePath}.",
            phase,
            _log.FilePath,
            targetWasModified,
            ex);
    }

    private static string CancelText(BlockDevice target) =>
        target.DestructiveWritesStarted
            ? "The copy was cancelled. The target disk is incomplete and is not safe to boot. You can run the copy again; that erases the target and starts over."
            : "The copy was cancelled before the target disk was changed.";

    private static ulong AlignCopy(ulong length, int sectorSize)
    {
        var unit = (ulong)sectorSize;
        return length / unit * unit;
    }

    private static double CopyFraction(ulong done, ulong total)
    {
        if (total == 0)
            return 0.9;
        return 0.04 + 0.88 * Math.Min(1d, done / (double)total);
    }

    private static void Report(IProgress<CopyProgress>? progress, string phase, double fraction, ulong done, ulong total, System.Diagnostics.Stopwatch? watch)
    {
        double? speed = null;
        TimeSpan? remaining = null;
        if (watch is not null && watch.Elapsed.TotalSeconds >= 0.5 && done > 0)
        {
            speed = done / watch.Elapsed.TotalSeconds;
            if (speed > 1 && total > done)
                remaining = TimeSpan.FromSeconds((total - done) / speed.Value);
        }

        progress?.Report(new CopyProgress(phase, Math.Clamp(fraction, 0, 1), done, total, speed, remaining));
    }

        private sealed record PartitionJob(
        PlannedPartition Partition,
        IReadOnlyList<(ulong Offset, ulong Length)> Runs,
        ulong BytesToCopy,
        NtfsBootSector? Boot,
        ulong FilesystemBytes,
        byte[]? PatchedBitmap,
        ulong BitmapVolumeOffset,
        bool Shadowed);
}
