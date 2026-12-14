using System.Diagnostics;
using System.Runtime.Versioning;
using Keelson;
using System.Security.Cryptography;
using System.Security.Principal;
using Keelson.Windows;
using Xunit;

[assembly: SupportedOSPlatform("windows")]

namespace Keelson.IntegrationTests;

/// <summary>
/// Clones one attached VHDX onto another with the real Windows disk stack.
/// The source is a small GPT disk with files, not a full Windows installation.
/// Boot files are then written with bcdboot from the machine's own Windows directory
/// onto the target EFI partition. This does not boot a PC and it does not touch disk 0
/// unless that disk is proven to be the test VHDX.
/// </summary>
public class VhdxCloneTests
{
    [WindowsAdminFact(Timeout = 600000)]
    public void Clone_vhdx_copies_files_extends_ntfs_and_bcdboot_writes_boot_files()
    {
        var root = Path.Combine(Path.GetTempPath(), "keelson-vhdx-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var sourcePath = Path.Combine(root, "source.vhdx");
        var targetPath = Path.Combine(root, "target.vhdx");
        var sourceLetter = FreeLetter();
        var targetLetter = FreeLetter(sourceLetter);
        var efiLetter = FreeLetter(sourceLetter, targetLetter);
        string? mountedTarget = null;
        string? mountedEfi = null;
        try
        {
            RunDiskpart($"""
                create vdisk file="{sourcePath}" maximum=512 type=expandable
                select vdisk file="{sourcePath}"
                attach vdisk
                """);
            TryDiskpart($"""
                select vdisk file="{sourcePath}"
                online disk
                attributes disk clear readonly
                """);
            RunDiskpart($"""
                select vdisk file="{sourcePath}"
                convert gpt
                create partition efi size=100
                format fs=fat32 quick label=ESP
                assign letter={sourceLetter}
                create partition msr size=16
                create partition primary
                format fs=ntfs quick label=OS
                assign letter={targetLetter}
                """);

            var marker = Path.Combine($"{targetLetter}:\\", "Keelson", "marker.bin");
            Directory.CreateDirectory(Path.GetDirectoryName(marker)!);
            var payload = RandomNumberGenerator.GetBytes(256 * 1024);
            File.WriteAllBytes(marker, payload);
            File.WriteAllText(Path.Combine($"{sourceLetter}:\\", "EFI", "Keelson", "copied.txt"), "efi-marker");

            var sourceDisk = RequireVhdx(sourcePath, expectedMegabytes: 512);
            var log = new FileOperationLog(Path.Combine(root, "logs"));
            var service = new WindowsMigrationService(log);
            var snapshot = service.Scan();
            var source = snapshot.Disks.Single(disk => disk.Number == sourceDisk);
            AssertNotSystemDisk(snapshot, source.Number);

            RunDiskpart($"""
                create vdisk file="{targetPath}" maximum=768 type=expandable
                select vdisk file="{targetPath}"
                attach vdisk
                """);
            TryDiskpart($"""
                select vdisk file="{targetPath}"
                online disk
                attributes disk clear readonly
                """);
            RunDiskpart($"""
                select vdisk file="{targetPath}"
                convert gpt
                create partition primary
                format fs=ntfs quick
                """);
            var targetDisk = RequireVhdx(targetPath, expectedMegabytes: 768);
            Assert.NotEqual(sourceDisk, targetDisk);
            snapshot = service.Scan();
            var target = snapshot.Disks.Single(disk => disk.Number == targetDisk);
            AssertNotSystemDisk(snapshot, target.Number);

            var result = service.Clone(
                new CloneRequest(source.Number, source.Serial, source.SizeBytes, target.Number, target.Serial, target.SizeBytes, "ERASE", true),
                new Progress<CopyProgress>(_ => { }),
                CancellationToken.None);
            Assert.True(result.Success, result.Summary + Environment.NewLine + string.Join(Environment.NewLine, result.Warnings));

            DiskInfo cloned = null!;
            for (var attempt = 0; attempt < 15; attempt++)
            {
                snapshot = service.Scan();
                cloned = snapshot.Disks.Single(disk => disk.Number == targetDisk);
                if (cloned.Partitions.Any(partition => partition.FileSystem == FileSystemKind.Fat32)
                    && cloned.Partitions.Any(partition => partition.FileSystem == FileSystemKind.Ntfs))
                    break;
                Thread.Sleep(1000);
            }
            var windows = cloned.Partitions.Single(partition => partition.FileSystem == FileSystemKind.Ntfs && partition.LengthBytes > 200UL * 1024 * 1024);
            var efi = cloned.Partitions.Single(partition => partition.FileSystem == FileSystemKind.Fat32);
            var sourceWindows = source.Partitions.Single(partition => partition.FileSystem == FileSystemKind.Ntfs && partition.LengthBytes > 100UL * 1024 * 1024);
            Assert.True(windows.LengthBytes > sourceWindows.LengthBytes, "The Windows partition should grow onto the larger VHDX.");

            mountedTarget = windows.DriveLetter ?? AssignLetter(targetDisk, windows.Number, FreeLetter());
            var copied = Path.Combine(mountedTarget + "\\", "Keelson", "marker.bin");
            Assert.True(File.Exists(copied), "The marker file was not on the cloned NTFS volume.");
            Assert.Equal(SHA256.HashData(payload), SHA256.HashData(File.ReadAllBytes(copied)));

            mountedEfi = efi.DriveLetter ?? AssignLetter(targetDisk, efi.Number, efiLetter);
            Assert.Equal("efi-marker", File.ReadAllText(Path.Combine(mountedEfi + "\\", "EFI", "Keelson", "copied.txt")).Trim());
            var windowsDir = Path.GetFullPath(Path.Combine(Environment.SystemDirectory, ".."));
            BcdBootRepair.WriteBootFiles(windowsDir, mountedEfi[0], log, CancellationToken.None);
            var efiRoot = mountedEfi + "\\";
            Assert.True(File.Exists(Path.Combine(efiRoot, "EFI", "Microsoft", "Boot", "BCD")));
            Assert.True(
                File.Exists(Path.Combine(efiRoot, "EFI", "Boot", "bootx64.efi"))
                || File.Exists(Path.Combine(efiRoot, "EFI", "Microsoft", "Boot", "bootmgfw.efi")));
        }
        finally
        {
            TryDiskpart($"""
                select vdisk file="{sourcePath}"
                detach vdisk
                select vdisk file="{targetPath}"
                detach vdisk
                """);
            try { Directory.Delete(root, recursive: true); } catch { /* the files may still be locked for a moment */ }
        }
    }

    private static int RequireVhdx(string path, int expectedMegabytes)
    {
        var numberText = PowerShell($"(Get-DiskImage -ImagePath '{path.Replace("'", "''")}' | Get-Disk).Number");
        if (!int.TryParse(numberText.Trim(), out var number))
            throw new InvalidOperationException($"Could not resolve the VHDX disk number for {path}. PowerShell said: {numberText}");
        var sizeText = PowerShell($"(Get-Disk -Number {number}).Size");
        if (!ulong.TryParse(sizeText.Trim(), out var size))
            throw new InvalidOperationException($"Could not read the size of disk {number}. PowerShell said: {sizeText}");
        var expected = (ulong)expectedMegabytes * 1024 * 1024;
        if (size < expected - 16UL * 1024 * 1024 || size > expected + 16UL * 1024 * 1024)
            throw new InvalidOperationException($"Disk {number} is {size} bytes, which is not the test VHDX ({expected} bytes). Refusing to continue.");
        return number;
    }

    private static void AssertNotSystemDisk(MachineSnapshot snapshot, int number)
    {
        if (number == snapshot.SystemDiskNumber || snapshot.Disks.Any(disk => disk.Number == number && disk.IsSystemDisk))
            throw new InvalidOperationException($"Refusing to use disk {number} because it is the running system disk.");
    }

    private static string AssignLetter(int disk, int partition, char letter)
    {
        RunDiskpart($"""
            select disk {disk}
            select partition {partition}
            assign letter={letter}
            """);
        return letter.ToString();
    }

    private static char FreeLetter(params char[] reserved)
    {
        var used = 0;
        for (var letter = 'A'; letter <= 'Z'; letter++)
        {
            if (Directory.Exists(letter + ":\\") || reserved.Contains(letter))
                used |= 1 << (letter - 'A');
        }

        for (var letter = 'Z'; letter >= 'R'; letter--)
        {
            if ((used & (1 << (letter - 'A'))) == 0)
                return letter;
        }

        throw new InvalidOperationException("No free drive letter for the VHDX test.");
    }

    private static void RunDiskpart(string script)
    {
        var output = Diskpart(script);
        if (output.Contains("DiskPart encountered an error", StringComparison.OrdinalIgnoreCase)
            || output.Contains("The arguments specified for this command are not valid", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(output);
        }
    }

    private static void TryDiskpart(string script)
    {
        try { Diskpart(script); } catch { /* detach is cleanup */ }
    }

    private static string Diskpart(string script)
    {
        var file = Path.GetTempFileName();
        File.WriteAllText(file, script);
        try
        {
            return Run("diskpart.exe", $"/s \"{file}\"", TimeSpan.FromMinutes(3));
        }
        finally
        {
            File.Delete(file);
        }
    }

    private static string PowerShell(string command) =>
        Run("powershell.exe", $"-NoProfile -NonInteractive -Command \"{command}\"", TimeSpan.FromMinutes(2));

    private static string Run(string file, string arguments, TimeSpan timeout)
    {
        var start = new ProcessStartInfo(file, arguments)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        using var process = Process.Start(start) ?? throw new InvalidOperationException($"Could not start {file}.");
        var stdout = process.StandardOutput.ReadToEnd();
        var stderr = process.StandardError.ReadToEnd();
        if (!process.WaitForExit((int)timeout.TotalMilliseconds))
        {
            try { process.Kill(entireProcessTree: true); } catch { /* already exiting */ }
            throw new TimeoutException(file + " timed out. " + stdout + stderr);
        }

        if (process.ExitCode != 0)
            throw new InvalidOperationException($"{file} exited {process.ExitCode}. {stdout} {stderr}");
        return stdout + stderr;
    }
}

public sealed class WindowsAdminFactAttribute : FactAttribute
{
    public WindowsAdminFactAttribute()
    {
        if (!OperatingSystem.IsWindows())
        {
            Skip = "Requires Windows.";
            return;
        }

        try
        {
            if (!IsAdmin())
                Skip = "Requires an elevated Windows process. The VHDX clone test attaches virtual disks and writes them.";
        }
        catch (Exception)
        {
            Skip = "Requires Windows.";
        }
    }

    private static bool IsAdmin()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }
}
