namespace Keelson;

public static class PartitionClassifier
{
    public static PartitionRole Classify(PartitionInfo partition)
    {
        if (partition.ContainsWindows)
            return PartitionRole.Windows;
        if (partition.TypeId == GptTypes.EfiSystem)
            return PartitionRole.EfiSystem;
        if (partition.TypeId == GptTypes.MicrosoftReserved)
            return PartitionRole.MicrosoftReserved;
        if (partition.TypeId == GptTypes.WindowsRecovery || NameLooksLikeRecovery(partition.Name))
            return PartitionRole.Recovery;
        if (partition.FileSystem == FileSystemKind.Ntfs)
            return PartitionRole.Data;
        return PartitionRole.Unknown;
    }

    public static string DisplayName(PartitionInfo partition)
    {
        var role = partition.Role == PartitionRole.Unknown ? Classify(partition) : partition.Role;
        if (!string.IsNullOrWhiteSpace(partition.Label))
            return partition.Label!;
        if (!string.IsNullOrWhiteSpace(partition.Name))
            return partition.Name;
        return role switch
        {
            PartitionRole.EfiSystem => "EFI system",
            PartitionRole.MicrosoftReserved => "Microsoft reserved",
            PartitionRole.Windows => "Windows",
            PartitionRole.Recovery => "Recovery",
            PartitionRole.Data => "Data",
            _ => $"Partition {partition.Number}"
        };
    }

    private static bool NameLooksLikeRecovery(string name) =>
        name.Contains("recovery", StringComparison.OrdinalIgnoreCase)
        || name.Contains("winre", StringComparison.OrdinalIgnoreCase);
}

public static class LayoutPlanner
{
    public const ulong Alignment = 1024 * 1024;

    public static LayoutResult Plan(
        DiskInfo source,
        DiskInfo target,
        IIdSource ids,
        IReadOnlyDictionary<int, ulong>? minimumBytes = null)
    {
        if (source.Number == target.Number)
            return new LayoutResult.No("The source and target are the same disk.");
        if (source.PartitionTable != PartitionTableKind.Gpt)
            return new LayoutResult.No("Keelson copies GUID (GPT) disks. This source uses a different partition table. A UEFI Windows disk is GPT.");
        if (source.Partitions.Any(partition => GptTypes.IsDynamic(partition.TypeId)))
            return new LayoutResult.No("This is a dynamic disk (Logical Disk Manager). Keelson only copies basic GPT disks.");
        if (source.Partitions.Any(partition => partition.FileSystem == FileSystemKind.Refs))
            return new LayoutResult.No("A partition is formatted as ReFS. Keelson does not copy ReFS volumes.");
        if (source.SectorSize != target.SectorSize)
            return new LayoutResult.No($"The source uses {source.SectorSize}-byte sectors and the target uses {target.SectorSize}-byte sectors. Keelson does not convert between them.");
        if (source.SectorSize is not (512 or 4096))
            return new LayoutResult.No($"Keelson does not copy disks with {source.SectorSize}-byte sectors.");
        if (target.SizeBytes < Alignment * 8 || target.SizeBytes % (ulong)target.SectorSize != 0)
            return new LayoutResult.No("The target disk is too small, or its size is not a whole number of sectors.");
        if (source.Partitions.Count == 0)
            return new LayoutResult.No("The source disk has no partitions.");

        foreach (var partition in source.Partitions)
        {
            if (partition.LengthBytes == 0
                || partition.OffsetBytes % (ulong)source.SectorSize != 0
                || partition.LengthBytes % (ulong)source.SectorSize != 0)
            {
                return new LayoutResult.No($"Partition {partition.Number} is empty or not aligned to the sector size, so Keelson will not copy this disk.");
            }
        }

        var ordered = source.Partitions.OrderBy(partition => partition.OffsetBytes).ToList();
        var flexInfo = ordered.FirstOrDefault(partition => partition.ContainsWindows)
            ?? ordered.Where(CanFlex).OrderByDescending(partition => partition.LengthBytes).FirstOrDefault();

        var before = ordered.Where(partition => flexInfo is null || partition.OffsetBytes < flexInfo.OffsetBytes).ToList();
        var after = ordered.Where(partition => flexInfo is not null && partition.OffsetBytes > flexInfo.OffsetBytes).ToList();

        var reserve = Alignment;
        var gptTail = (ulong)source.SectorSize * (2 + (ulong)GptCodec.EntrySectors(source.SectorSize));
        if (reserve < gptTail)
            reserve = SectorIo.AlignUp(gptTail, Alignment);

        if (target.SizeBytes <= reserve + Alignment)
            return new LayoutResult.No("The target disk is too small for a GPT layout.");

        ulong cursor = Alignment;
        var placed = new List<(PartitionInfo Source, ulong Offset, ulong Length, bool Flex)>();
        foreach (var partition in before)
        {
            cursor = SectorIo.AlignUp(cursor, Alignment);
            placed.Add((partition, cursor, partition.LengthBytes, false));
            cursor += partition.LengthBytes;
        }

        var end = target.SizeBytes - reserve;
        var afterPlaced = new List<(PartitionInfo Source, ulong Offset, ulong Length)>();
        for (var index = after.Count - 1; index >= 0; index--)
        {
            var partition = after[index];
            if (end < partition.LengthBytes)
                return new LayoutResult.No(TooSmall(partition, partition.LengthBytes, end));
            var start = SectorIo.AlignDown(end - partition.LengthBytes, Alignment);
            if (start + partition.LengthBytes > target.SizeBytes - (ulong)target.SectorSize)
                return new LayoutResult.No(TooSmall(partition, partition.LengthBytes, end));
            afterPlaced.Add((partition, start, partition.LengthBytes));
            end = start;
        }

        afterPlaced.Reverse();
        var flexEnd = end;
        ulong flexStart = SectorIo.AlignUp(cursor, Alignment);
        ulong flexLength = 0;
        if (flexInfo is not null)
        {
            if (flexEnd < flexStart)
                return new LayoutResult.No("The partitions do not fit on the target disk. The fixed partitions alone are larger than the target.");
            flexLength = flexEnd - flexStart;
            var floor = Floor(flexInfo, minimumBytes);
            var hasMeasurement = minimumBytes is not null && minimumBytes.ContainsKey(flexInfo.Number);
            if (flexLength < flexInfo.LengthBytes && !hasMeasurement)
            {
                return new LayoutResult.No(
                    "The target disk is smaller than the source. Keelson will not shrink a partition until it has measured which NTFS clusters are in use, and that measurement is not available.");
            }

            if (floor == ulong.MaxValue || flexLength < floor)
            {
                var needed = floor == ulong.MaxValue && minimumBytes is not null && minimumBytes.TryGetValue(flexInfo.Number, out var measured)
                    ? measured
                    : floor;
                return new LayoutResult.No(
                    $"The target is too small. {PartitionClassifier.DisplayName(flexInfo)} needs {Human.Bytes(needed == ulong.MaxValue ? flexInfo.LengthBytes : needed)} for the data already stored there, and the target has {Human.Bytes(flexLength)} left after the other partitions.");
            }

            if (flexInfo.FileSystem != FileSystemKind.Ntfs && flexLength < flexInfo.LengthBytes)
                return new LayoutResult.No($"{PartitionClassifier.DisplayName(flexInfo)} is not NTFS, so Keelson cannot shrink it to fit the smaller disk.");

            placed.Add((flexInfo, flexStart, flexLength, true));
        }
        else if (cursor > target.SizeBytes - reserve)
        {
            return new LayoutResult.No("The partitions do not fit on the target disk.");
        }

        foreach (var partition in afterPlaced)
            placed.Add((partition.Source, partition.Offset, partition.Length, false));

        var usedIds = new HashSet<Guid>();
        var planned = new List<PlannedPartition>();
        foreach (var item in placed.OrderBy(item => item.Offset))
        {
            var id = NextGuid(ids, usedIds, item.Source.UniqueId, source.GptDiskId);
            var role = item.Source.Role == PartitionRole.Unknown ? PartitionClassifier.Classify(item.Source) : item.Source.Role;
            planned.Add(new PlannedPartition
            {
                SourceNumber = item.Source.Number,
                Role = role,
                TypeId = item.Source.TypeId == Guid.Empty ? GptTypes.BasicData : item.Source.TypeId,
                UniqueId = id,
                Attributes = item.Source.Attributes,
                Name = PartitionClassifier.DisplayName(item.Source),
                SourceOffset = item.Source.OffsetBytes,
                SourceLength = item.Source.LengthBytes,
                TargetOffset = item.Offset,
                TargetLength = item.Length,
                FileSystem = item.Source.FileSystem,
                ContainsWindows = item.Source.ContainsWindows,
                UsedClustersOnly = item.Source.FileSystem == FileSystemKind.Ntfs,
                VolumePath = item.Source.VolumePath,
                DriveLetter = item.Source.DriveLetter,
                VolumeBytes = item.Source.VolumeBytes,
                FreeBytes = item.Source.FreeBytes
            });
        }

        var diskId = NextGuid(ids, usedIds, source.GptDiskId ?? Guid.Empty, null);
        var signature = ids.NewSignature();
        if (signature == 0)
            signature = 1;
        PlannedPartition? flex = null;
        if (flexInfo is not null)
            flex = planned.FirstOrDefault(partition => partition.SourceNumber == flexInfo.Number && partition.SourceOffset == flexInfo.OffsetBytes);
        var windows = planned.FirstOrDefault(partition => partition.ContainsWindows);
        var efi = planned.FirstOrDefault(partition => partition.Role == PartitionRole.EfiSystem);

        return new LayoutResult.Ok(new ClonePlan
        {
            Source = source,
            Target = target,
            TargetDiskId = diskId,
            TargetMbrSignature = signature,
            Partitions = planned,
            WindowsPartition = windows,
            EfiPartition = efi,
            FlexPartition = flex,
            GrowsFlex = flex is { FileSystem: FileSystemKind.Ntfs } && flex.TargetLength > flex.SourceLength,
            ShrinksFlex = flex is { FileSystem: FileSystemKind.Ntfs } && flex.TargetLength < flex.SourceLength
        });
    }

    private static bool CanFlex(PartitionInfo partition) =>
        partition.FileSystem == FileSystemKind.Ntfs
        && !partition.ContainsWindows
        && PartitionClassifier.Classify(partition) is not PartitionRole.Recovery and not PartitionRole.EfiSystem and not PartitionRole.MicrosoftReserved;

    private static ulong Floor(PartitionInfo partition, IReadOnlyDictionary<int, ulong>? minimumBytes)
    {
        if (minimumBytes is null || !minimumBytes.TryGetValue(partition.Number, out var measured))
            return partition.LengthBytes;
        if (measured > partition.LengthBytes)
            return ulong.MaxValue;
        var aligned = SectorIo.AlignUp(Math.Max(measured, Alignment), Alignment);
        if (aligned > partition.LengthBytes)
            aligned = partition.LengthBytes;
        return aligned < measured ? ulong.MaxValue : aligned;
    }

    private static Guid NextGuid(IIdSource ids, HashSet<Guid> used, Guid avoid, Guid? alsoAvoid)
    {
        for (var attempt = 0; attempt < 8; attempt++)
        {
            var id = ids.NewGuid();
            if (id == Guid.Empty || id == avoid || id == alsoAvoid || !used.Add(id))
                continue;
            return id;
        }

        throw new InvalidOperationException("Could not allocate a new disk or partition id.");
    }

    private static string TooSmall(PartitionInfo partition, ulong needed, ulong available) =>
        $"The target is too small. {PartitionClassifier.DisplayName(partition)} is {Human.Bytes(needed)} and only {Human.Bytes(available)} is free.";
}
