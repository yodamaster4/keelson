namespace Keelson.Tests;

public class WindowsInstallTests
{
    [Fact]
    public void Drive_letter_that_already_has_a_colon_is_not_given_another()
    {
        var paths = WindowsInstall.CandidatePaths("C:", null);

        Assert.Equal(@"C:\Windows\System32\ntoskrnl.exe", Assert.Single(paths));
        Assert.DoesNotContain(paths, path => path.Contains("C::", StringComparison.Ordinal));
    }

    [Fact]
    public void Bare_letter_and_volume_path_both_point_at_ntoskrnl()
    {
        Assert.Equal(@"D:\", WindowsInstall.DriveRoot("d"));
        Assert.Equal(@"D:\", WindowsInstall.DriveRoot(@"D:\"));
        var volume = @"\\?\Volume{11111111-2222-3333-4444-555555555555}\";
        var paths = WindowsInstall.CandidatePaths(null, volume.TrimEnd('\\'));

        Assert.Equal(volume + @"Windows\System32\ntoskrnl.exe", Assert.Single(paths));
    }

    [Fact]
    public void Windows_is_detected_from_the_letter_or_the_volume_path()
    {
        Assert.True(WindowsInstall.Contains("C:", null, path => path == @"C:\Windows\System32\ntoskrnl.exe"));
        Assert.False(WindowsInstall.Contains("C:", null, path => path == @"C::\Windows\System32\ntoskrnl.exe"));
        var volume = @"\\?\Volume{aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee}\";
        Assert.True(WindowsInstall.Contains(null, volume, path => path == volume + @"Windows\System32\ntoskrnl.exe"));
    }

    [Fact]
    public void Running_system_volume_is_marked_windows_when_no_partition_was_detected()
    {
        var partitions = new[]
        {
            new PartitionInfo { Number = 1, IsRunningSystemVolume = false },
            new PartitionInfo { Number = 2, IsRunningSystemVolume = true, Label = "OS" }
        };

        var marked = WindowsInstall.WithRunningSystemMarked(partitions);

        Assert.False(marked[0].ContainsWindows);
        Assert.True(marked[1].ContainsWindows);
        Assert.Equal(PartitionRole.Windows, marked[1].Role);
    }

    [Fact]
    public void System_disk_clone_is_blocked_when_windows_still_cannot_be_identified()
    {
        var source = Fixtures.LaptopSource() with
        {
            IsSystemDisk = true,
            Partitions = Fixtures.LaptopSource().Partitions.Select(partition => partition with { ContainsWindows = false, Role = PartitionRole.Data }).ToArray()
        };
        var target = Fixtures.TargetDisk(60);
        var machine = Fixtures.Machine(source, target) with { FastStartupEnabled = true };
        var report = OperationGuard.AssessClone(machine, source, target, "ERASE", true, null);

        Assert.Contains(report.Items, item => item.Severity == Severity.Blocker && item.Text.Contains("could not find the Windows installation"));
        Assert.DoesNotContain(report.Items, item => item.Text.Contains("Fast Startup", StringComparison.OrdinalIgnoreCase));
        Assert.False(report.CanProceed);
    }
}
