using System.Diagnostics;

namespace Keelson.Windows;

public sealed class BcdBootRepair : IBootRepair
{
    private readonly IOperationLog _log;

    public BcdBootRepair(IOperationLog log) => _log = log;

    public void RebuildUefi(int diskNumber, ulong windowsOffset, ulong efiOffset, CancellationToken cancellationToken)
    {
        var windows = VolumeLocator.WaitFor(diskNumber, windowsOffset, TimeSpan.FromSeconds(20), _log)
            ?? throw new IOException($"The copied Windows partition did not appear on disk {diskNumber}.");
        var efi = VolumeLocator.WaitFor(diskNumber, efiOffset, TimeSpan.FromSeconds(20), _log)
            ?? throw new IOException($"The copied EFI partition did not appear on disk {diskNumber}.");
        var windowsLetter = MountIfNeeded(windows.Volume, out var removeWindows);
        var efiLetter = MountIfNeeded(efi.Volume, out var removeEfi);
        try
        {
            var windowsDir = Path.Combine(windowsLetter + ":\\", "Windows");
            if (!File.Exists(Path.Combine(windowsDir, "System32", "ntoskrnl.exe")))
                throw new IOException($"The copied partition does not contain Windows at {windowsDir}.");
            WriteBootFiles(windowsDir, efiLetter, _log, cancellationToken);
        }
        finally
        {
            if (removeWindows)
                Unmount(windowsLetter);
            if (removeEfi)
                Unmount(efiLetter);
        }
    }

    public static void WriteBootFiles(string windowsDirectory, char efiLetter, IOperationLog log, CancellationToken cancellationToken)
    {
        var exe = Path.Combine(Environment.SystemDirectory, "bcdboot.exe");
        if (!File.Exists(exe))
            throw new IOException($"bcdboot was not found at {exe}.");
        // /s writes the boot files onto the target EFI partition and does not add a firmware
        // boot entry on this PC. /f UEFI asks for \EFI\Boot\bootx64.efi. /c starts a fresh BCD
        // so the copy does not keep the source disk's old partition ids.
        var args = $"\"{windowsDirectory}\" /s {efiLetter}: /f UEFI /c";
        log.Info($"Running {exe} {args}");
        var start = new ProcessStartInfo(exe, args)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        using var process = Process.Start(start) ?? throw new IOException("Windows did not start bcdboot.");
        var output = process.StandardOutput.ReadToEnd();
        var error = process.StandardError.ReadToEnd();
        if (!process.WaitForExit(120000))
        {
            try { process.Kill(entireProcessTree: true); } catch { /* already leaving */ }
            throw new IOException("bcdboot did not finish within two minutes.");
        }

        cancellationToken.ThrowIfCancellationRequested();
        log.Info($"bcdboot exited {process.ExitCode}. {output} {error}".Trim());
        if (process.ExitCode != 0)
            throw new IOException($"bcdboot failed with exit code {process.ExitCode}. {output} {error}".Trim());
    }

    private char MountIfNeeded(string volume, out bool assigned)
    {
        var existing = ExistingLetter(volume);
        if (existing is char letter)
        {
            assigned = false;
            return letter;
        }

        var free = FreeLetter();
        var mount = $"{free}:\\";
        var name = volume.EndsWith('\\') ? volume : volume + "\\";
        if (!Native.SetVolumeMountPoint(mount, name))
            Native.Throw($"Could not assign drive letter {free}:");
        assigned = true;
        _log.Info($"Assigned {free}: to {name}");
        return free;
    }

    private static void Unmount(char letter)
    {
        Native.DeleteVolumeMountPoint($"{letter}:\\");
    }

    private static char? ExistingLetter(string volume)
    {
        var buffer = new char[512];
        if (!Native.GetVolumePathNamesForVolumeName(volume.EndsWith('\\') ? volume : volume + "\\", buffer, (uint)buffer.Length, out _))
            return null;
        var text = new string(buffer);
        foreach (var part in text.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            if (part.Length >= 2 && part[1] == ':')
                return char.ToUpperInvariant(part[0]);
        }

        return null;
    }

    private static char FreeLetter()
    {
        var used = Native.GetLogicalDrives();
        for (var letter = 'Z'; letter >= 'D'; letter--)
        {
            if ((used & (1u << (letter - 'A'))) == 0)
                return letter;
        }

        throw new IOException("There is no free drive letter for the copied partitions.");
    }
}

public sealed class WindowsVolumeExtender : INtfsExtender
{
    private readonly IOperationLog _log;

    public WindowsVolumeExtender(IOperationLog log) => _log = log;

    public void Extend(int diskNumber, ulong partitionOffset, ulong newLengthBytes, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var volume = VolumeLocator.WaitFor(diskNumber, partitionOffset, TimeSpan.FromSeconds(20), _log)
            ?? throw new IOException($"The partition at offset {partitionOffset} on disk {diskNumber} did not come online, so it was not extended.");
        using var handle = Native.Open(volume.Volume.TrimEnd('\\'), write: true, unbuffered: false);
        var input = new byte[8];
        var sectors = newLengthBytes / 512;
        // Prefer the volume's own sector size when Windows reports one.
        try
        {
            if (Native.GetDiskFreeSpace(volume.Volume, out _, out var bytesPerSector, out _, out _) && bytesPerSector is 512 or 4096)
                sectors = newLengthBytes / bytesPerSector;
        }
        catch
        {
            // 512-byte sectors are the usual logical size for the extend call.
        }

        System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(input, (long)sectors);
        if (!Native.Control(handle, ControlCodes.FsctlExtendVolume, input, null, out _))
            Native.Throw($"Could not extend the filesystem to {newLengthBytes} bytes");
        _log.Info($"Extended the volume on disk {diskNumber} to {newLengthBytes} bytes.");
    }
}
