namespace Keelson;

public static class OperationGuard
{
    public const string ErasePhrase = "ERASE";

    public static int? DiskOfPath(MachineSnapshot machine, string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return null;
        string root;
        try
        {
            root = Path.GetPathRoot(Path.GetFullPath(path)) ?? "";
        }
        catch (Exception)
        {
            return null;
        }

        if (root.Length < 2 || root[1] != ':')
            return null;
        var letter = char.ToUpperInvariant(root[0]);
        foreach (var disk in machine.Disks)
        {
            foreach (var partition in disk.Partitions)
            {
                if (partition.DriveLetter is { Length: > 0 } drive && char.ToUpperInvariant(drive[0]) == letter)
                    return disk.Number;
            }
        }

        return null;
    }

    public static PreflightReport AssessClone(
        MachineSnapshot machine,
        DiskInfo? source,
        DiskInfo? target,
        string confirmation,
        bool batteryRiskAccepted,
        LayoutResult? layout,
        int? forbiddenTargetDisk = null)
    {
        var items = new List<PreflightItem>();
        if (source is null || target is null)
        {
            items.Add(new PreflightItem(Severity.Blocker, "Choose both a source disk and a target disk."));
            return new PreflightReport(items);
        }

        AddDiskPairIssues(items, machine, source, target, forbiddenTargetDisk);
        AddBitLocker(items, source);
        AddPower(items, machine, batteryRiskAccepted, erasing: true);
        AddPhrase(items, confirmation, target);

        if (!string.IsNullOrWhiteSpace(source.Problem))
            items.Add(new PreflightItem(Severity.Blocker, source.Problem));
        if (!string.IsNullOrWhiteSpace(target.Problem))
            items.Add(new PreflightItem(Severity.Blocker, target.Problem));

        if (layout is LayoutResult.No rejected)
            items.Add(new PreflightItem(Severity.Blocker, rejected.Reason));
        else if (layout is LayoutResult.Ok ok)
            DescribeLayout(items, ok.Plan);
        else if (source.PartitionTable == PartitionTableKind.Gpt && items.All(item => item.Severity != Severity.Blocker))
            items.Add(new PreflightItem(Severity.Info, "The layout will be checked again immediately before anything is written."));

        if (source.IsSystemDisk)
            items.Add(new PreflightItem(Severity.Info, "The source is the disk Windows is running from. Keelson takes a shadow copy so the system can stay on."));
        if (source.IsSystemDisk && !source.Partitions.Any(partition => partition.ContainsWindows))
            items.Add(new PreflightItem(Severity.Blocker, "Keelson could not find the Windows installation on the disk Windows is running from. The copy is stopped so the new disk is not left without UEFI boot files."));

        return new PreflightReport(items);
    }

    public static PreflightReport AssessImageSave(MachineSnapshot machine, DiskInfo? source, string folderPath)
    {
        var items = new List<PreflightItem>();
        if (source is null)
        {
            items.Add(new PreflightItem(Severity.Blocker, "Choose the disk to save."));
            return new PreflightReport(items);
        }

        if (source.PartitionTable != PartitionTableKind.Gpt)
            items.Add(new PreflightItem(Severity.Blocker, "Keelson saves images of GUID (GPT) disks."));
        if (source.Partitions.Any(partition => GptTypes.IsDynamic(partition.TypeId)))
            items.Add(new PreflightItem(Severity.Blocker, "This is a dynamic disk. Keelson only images basic GPT disks."));
        if (source.Partitions.Any(partition => partition.FileSystem == FileSystemKind.Refs))
            items.Add(new PreflightItem(Severity.Blocker, "A partition is ReFS. Keelson does not image ReFS volumes."));
        AddBitLocker(items, source);
        if (!string.IsNullOrWhiteSpace(source.Problem))
            items.Add(new PreflightItem(Severity.Blocker, source.Problem));

        if (string.IsNullOrWhiteSpace(folderPath))
        {
            items.Add(new PreflightItem(Severity.Blocker, "Choose a folder for the image file."));
        }
        else if (!Directory.Exists(folderPath))
        {
            items.Add(new PreflightItem(Severity.Blocker, "That folder does not exist."));
        }
        else
        {
            var host = DiskOfPath(machine, folderPath);
            if (host == source.Number)
                items.Add(new PreflightItem(Severity.Blocker, "The image cannot be written onto the disk being imaged. Choose a folder on a different disk."));
            else
                items.Add(new PreflightItem(Severity.Info, "The image stores used NTFS clusters and is hashed after it is written. Saving an image does not erase a disk."));
        }

        if (source.IsSystemDisk)
            items.Add(new PreflightItem(Severity.Info, "The source is the running Windows disk. Keelson takes a shadow copy first."));
        return new PreflightReport(items);
    }

    public static PreflightReport AssessRestore(
        MachineSnapshot machine,
        DiskInfo? target,
        string confirmation,
        bool batteryRiskAccepted,
        LayoutResult? layout,
        string? imageError,
        int? imageDiskNumber)
    {
        var items = new List<PreflightItem>();
        if (!string.IsNullOrWhiteSpace(imageError))
            items.Add(new PreflightItem(Severity.Blocker, imageError));
        if (target is null)
        {
            items.Add(new PreflightItem(Severity.Blocker, "Choose the disk that will receive the image."));
            return new PreflightReport(items);
        }

        AddDiskPairIssues(items, machine, source: null, target, imageDiskNumber ?? machine.ApplicationDiskNumber);
        if (target.IsSystemDisk || target.Partitions.Any(partition => partition.IsRunningSystemVolume))
            items.Add(new PreflightItem(Severity.Blocker, "The target is the disk Windows is running from. Keelson will not erase it."));
        AddPower(items, machine, batteryRiskAccepted, erasing: true);
        AddPhrase(items, confirmation, target);
        if (layout is LayoutResult.No rejected)
            items.Add(new PreflightItem(Severity.Blocker, rejected.Reason));
        else if (layout is LayoutResult.Ok ok)
            DescribeLayout(items, ok.Plan);
        return new PreflightReport(items);
    }

    private static void AddDiskPairIssues(List<PreflightItem> items, MachineSnapshot machine, DiskInfo? source, DiskInfo target, int? forbiddenTargetDisk)
    {
        if (source is not null && source.Number == target.Number)
            items.Add(new PreflightItem(Severity.Blocker, "Source and target are the same disk."));
        if (source is not null
            && source.Number != target.Number
            && !string.IsNullOrWhiteSpace(source.Serial)
            && string.Equals(source.Serial.Trim(), target.Serial.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            items.Add(new PreflightItem(Severity.Blocker, "Windows reported the same serial number for both disks. Keelson will not continue in case they are the same drive."));
        }

        if (target.IsSystemDisk || target.Partitions.Any(partition => partition.IsRunningSystemVolume) || target.Number == machine.SystemDiskNumber)
            items.Add(new PreflightItem(Severity.Blocker, "The target is the disk Windows is running from. Keelson will not erase it."));
        if (forbiddenTargetDisk is not null && target.Number == forbiddenTargetDisk)
        {
            var runningHere = forbiddenTargetDisk == machine.ApplicationDiskNumber;
            items.Add(new PreflightItem(
                Severity.Blocker,
                runningHere
                    ? "Keelson.exe is running from this disk, so it cannot be the target. Keelson stays open. Choose a different disk."
                    : "The image file is stored on this disk, so it cannot be the target. Choose a different disk."));
        }
        if (target.SizeBytes == 0)
            items.Add(new PreflightItem(Severity.Blocker, "The target disk reported a size of zero."));
        if (target.Bus == BusKind.StorageSpaces)
            items.Add(new PreflightItem(Severity.Blocker, "The target is a Storage Spaces virtual disk. Keelson does not write to Storage Spaces."));
        if (target.Bus == BusKind.Usb)
            items.Add(new PreflightItem(Severity.Warning, $"The target is attached by USB ({target.DisplayName}, {Human.Bytes(target.SizeBytes)}). That is normal for a drive in an enclosure. Confirm the model before erasing it."));
        if (target.IsOffline)
            items.Add(new PreflightItem(Severity.Info, "The target is offline. Keelson will bring it online to write the copy."));
        if (target.IsReadOnly)
            items.Add(new PreflightItem(Severity.Warning, "Windows has marked the target read-only. Keelson will try to clear that flag. If it cannot, the copy stops before erasing the disk."));
    }

    private static void AddBitLocker(List<PreflightItem> items, DiskInfo source)
    {
        foreach (var partition in source.Partitions)
        {
            var name = PartitionClassifier.DisplayName(partition);
            switch (partition.BitLocker)
            {
                case BitLockerStatus.Encrypted:
                case BitLockerStatus.EncryptionInProgress:
                case BitLockerStatus.DecryptionInProgress:
                    items.Add(new PreflightItem(Severity.Blocker, $"{name} is protected by BitLocker or still encrypted. Decrypt it fully in Windows first (see the readme). Keelson does not bypass BitLocker."));
                    break;
                case BitLockerStatus.Unknown when partition.ContainsWindows || partition.IsRunningSystemVolume || partition.FileSystem == FileSystemKind.Ntfs && partition.VolumePath is not null:
                    items.Add(new PreflightItem(Severity.Blocker, $"Keelson could not tell whether BitLocker is enabled on {name}. It will not copy this disk without a clear answer."));
                    break;
            }
        }
    }

    private static void AddPower(List<PreflightItem> items, MachineSnapshot machine, bool batteryRiskAccepted, bool erasing)
    {
        if (!erasing || !machine.HasBattery || machine.OnAcPower)
            return;
        if (!batteryRiskAccepted)
        {
            items.Add(new PreflightItem(Severity.Blocker, "This PC is running on battery. Connect power, or tick the battery acknowledgement. A power loss during the copy leaves the target disk unusable."));
            return;
        }

        items.Add(new PreflightItem(Severity.Warning, "This PC is on battery. You accepted that a power loss can leave the target disk unusable."));
    }

    private static void AddPhrase(List<PreflightItem> items, string confirmation, DiskInfo target)
    {
        if (confirmation == ErasePhrase)
        {
            items.Add(new PreflightItem(Severity.Warning, $"Confirmed. All data on {target.DisplayName} ({Human.Bytes(target.SizeBytes)}) will be erased."));
            return;
        }

        if (!string.IsNullOrEmpty(confirmation) && string.Equals(confirmation, ErasePhrase, StringComparison.OrdinalIgnoreCase))
        {
            items.Add(new PreflightItem(Severity.Blocker, "The confirmation word is case-sensitive. Type ERASE in capital letters."));
            return;
        }

        items.Add(new PreflightItem(Severity.Blocker, $"Type ERASE to confirm that everything on {target.DisplayName} will be erased."));
    }

    private static void DescribeLayout(List<PreflightItem> items, ClonePlan plan)
    {
        if (plan.ShrinksFlex && plan.FlexPartition is { } shrinking)
        {
            items.Add(new PreflightItem(
                Severity.Warning,
                $"{shrinking.Name} shrinks from {Human.Bytes(shrinking.SourceLength)} to {Human.Bytes(shrinking.TargetLength)}. Other partitions keep their size. Keelson checks the NTFS bitmap again before the first write and stops with the target untouched if files sit too far into the volume."));
        }
        else if (plan.GrowsFlex && plan.FlexPartition is { } growing)
        {
            items.Add(new PreflightItem(
                Severity.Info,
                $"{growing.Name} grows from {Human.Bytes(growing.SourceLength)} to {Human.Bytes(growing.TargetLength)}. The NTFS filesystem is extended to match after the copy."));
        }

        if (plan.WindowsPartition is null && !plan.Source.IsSystemDisk)
            items.Add(new PreflightItem(Severity.Warning, "No Windows installation was found on the source. The copy will not set up boot files."));
        else if (plan.EfiPartition is null)
            items.Add(new PreflightItem(Severity.Warning, "There is no EFI system partition, so Keelson cannot make the target boot on a UEFI PC."));
        else
            items.Add(new PreflightItem(Severity.Info, "After the copy, Keelson rebuilds UEFI boot files with bcdboot. The target gets a new disk id so both drives can stay attached."));

        items.Add(new PreflightItem(Severity.Info, "The first boot should be from the new disk alone. Shut the PC down fully before swapping disks, then install the new disk or pick it from the firmware boot menu. Do not boot with both copies attached if you can avoid it."));
    }
}
