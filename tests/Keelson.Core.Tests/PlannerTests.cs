namespace Keelson.Tests;

public class PlannerTests
{
    [Fact]
    public void Larger_target_grows_windows_and_keeps_recovery_at_the_end()
    {
        var plan = Plan(40, 60);
        Assert.True(plan.GrowsFlex);
        Assert.False(plan.ShrinksFlex);
        var efi = plan.Partitions.Single(partition => partition.Role == PartitionRole.EfiSystem);
        var windows = plan.WindowsPartition!;
        var recovery = plan.Partitions.Single(partition => partition.Role == PartitionRole.Recovery);
        Assert.Equal(1UL * Fixtures.Mb, efi.TargetOffset);
        Assert.Equal(8UL * Fixtures.Mb, efi.TargetLength);
        Assert.Equal(10UL * Fixtures.Mb, windows.TargetOffset);
        Assert.Equal(41UL * Fixtures.Mb, windows.TargetLength);
        Assert.Equal(8UL * Fixtures.Mb, recovery.TargetLength);
        Assert.Equal(51UL * Fixtures.Mb, recovery.TargetOffset);
        Assert.NotEqual(plan.Source.GptDiskId, plan.TargetDiskId);
        Assert.NotEqual(plan.Source.Partitions[2].UniqueId, windows.UniqueId);
        Assert.NotEqual(Guid.Empty, windows.UniqueId);
    }

    [Fact]
    public void Smaller_target_shrinks_only_the_windows_partition_when_the_measurement_fits()
    {
        var plan = Plan(40, 32, new Dictionary<int, ulong> { [3] = 11UL * Fixtures.Mb });
        Assert.True(plan.ShrinksFlex);
        var windows = plan.WindowsPartition!;
        var recovery = plan.Partitions.Single(partition => partition.Role == PartitionRole.Recovery);
        Assert.Equal(13UL * Fixtures.Mb, windows.TargetLength);
        Assert.Equal(8UL * Fixtures.Mb, recovery.TargetLength);
        Assert.True(recovery.TargetOffset > windows.TargetOffset);
        Assert.Equal(8UL * Fixtures.Mb, plan.EfiPartition!.TargetLength);
    }

    [Fact]
    public void Smaller_target_without_a_measurement_is_refused()
    {
        var result = LayoutPlanner.Plan(Fixtures.LaptopSource(), Fixtures.TargetDisk(32), new SequenceIds());
        var rejected = Assert.IsType<LayoutResult.No>(result);
        Assert.Contains("measured", rejected.Reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Smaller_target_is_refused_when_used_clusters_do_not_fit()
    {
        var result = LayoutPlanner.Plan(
            Fixtures.LaptopSource(),
            Fixtures.TargetDisk(32),
            new SequenceIds(),
            new Dictionary<int, ulong> { [3] = 18UL * Fixtures.Mb });
        var rejected = Assert.IsType<LayoutResult.No>(result);
        Assert.Contains("too small", rejected.Reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Mismatched_sector_sizes_and_mbr_sources_are_refused()
    {
        var source = Fixtures.LaptopSource() with { SectorSize = 4096 };
        var sector = Assert.IsType<LayoutResult.No>(LayoutPlanner.Plan(source, Fixtures.TargetDisk(64), new SequenceIds()));
        Assert.Contains("sector", sector.Reason, StringComparison.OrdinalIgnoreCase);

        var mbr = Fixtures.LaptopSource() with { PartitionTable = PartitionTableKind.Mbr };
        var table = Assert.IsType<LayoutResult.No>(LayoutPlanner.Plan(mbr, Fixtures.TargetDisk(64), new SequenceIds()));
        Assert.Contains("GPT", table.Reason);
    }

    [Fact]
    public void Guard_blocks_the_system_disk_the_same_disk_bitlocker_and_a_missing_erase()
    {
        var source = Fixtures.LaptopSource();
        var target = Fixtures.TargetDisk(60);
        var machine = Fixtures.Machine(source, target);

        var same = OperationGuard.AssessClone(machine, source, source, "ERASE", true, null);
        Assert.Contains(same.Items, item => item.Severity == Severity.Blocker && item.Text.Contains("same disk"));

        var system = OperationGuard.AssessClone(machine, source, source with { Number = 9, IsSystemDisk = true, Serial = "OTHER" }, "ERASE", true, LayoutPlanner.Plan(source, source with { Number = 9, IsSystemDisk = true, Serial = "OTHER", SizeBytes = target.SizeBytes }, new SequenceIds()));
        Assert.Contains(system.Items, item => item.Severity == Severity.Blocker && item.Text.Contains("running from"));

        var locked = source with
        {
            Partitions = source.Partitions.Select(partition => partition with { BitLocker = partition.ContainsWindows ? BitLockerStatus.Encrypted : partition.BitLocker }).ToArray()
        };
        var blocked = OperationGuard.AssessClone(machine, locked, target, "ERASE", true, LayoutPlanner.Plan(locked, target, new SequenceIds()));
        Assert.Contains(blocked.Items, item => item.Text.Contains("BitLocker"));

        var untyped = OperationGuard.AssessClone(machine, source, target, "erase", true, LayoutPlanner.Plan(source, target, new SequenceIds()));
        Assert.False(untyped.CanProceed);
        Assert.Contains(untyped.Items, item => item.Text.Contains("capital"));

        var ready = OperationGuard.AssessClone(machine, source, target, "ERASE", true, LayoutPlanner.Plan(source, target, new SequenceIds()));
        Assert.True(ready.CanProceed);
        Assert.Contains(ready.Items, item => item.Text.Contains("shadow copy", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Battery_blocks_until_the_risk_is_accepted_and_the_image_disk_cannot_be_the_target()
    {
        var source = Fixtures.LaptopSource();
        var target = Fixtures.TargetDisk(60);
        var machine = Fixtures.Machine(source, target) with { HasBattery = true, OnAcPower = false };
        var layout = LayoutPlanner.Plan(source, target, new SequenceIds());
        Assert.False(OperationGuard.AssessClone(machine, source, target, "ERASE", false, layout).CanProceed);
        Assert.True(OperationGuard.AssessClone(machine, source, target, "ERASE", true, layout).CanProceed);

        var restore = OperationGuard.AssessRestore(machine, target, "ERASE", true, layout, null, imageDiskNumber: target.Number);
        Assert.Contains(restore.Items, item => item.Severity == Severity.Blocker && item.Text.Contains("image file"));

        var fromHere = Fixtures.Machine(source, target) with { ApplicationDiskNumber = target.Number };
        var programDisk = OperationGuard.AssessClone(fromHere, source, target, "ERASE", true, layout, fromHere.ApplicationDiskNumber);
        Assert.Contains(programDisk.Items, item => item.Severity == Severity.Blocker && item.Text.Contains("running from this disk"));
        Assert.DoesNotContain(programDisk.Items, item => item.Text.Contains("quit", StringComparison.OrdinalIgnoreCase) || item.Text.Contains("close Keelson", StringComparison.OrdinalIgnoreCase));
    }

    private static ClonePlan Plan(int sourceMb, int targetMb, IReadOnlyDictionary<int, ulong>? minimum = null)
    {
        var source = Fixtures.LaptopSource() with { SizeBytes = (ulong)sourceMb * Fixtures.Mb };
        var result = LayoutPlanner.Plan(source, Fixtures.TargetDisk(targetMb), new SequenceIds(), minimum);
        return Assert.IsType<LayoutResult.Ok>(result).Plan;
    }
}
