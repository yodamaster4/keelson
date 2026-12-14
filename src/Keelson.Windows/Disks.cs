using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Keelson.Windows;

public sealed class WindowsPhysicalDisk : BlockDevice
{
    private readonly SafeFileHandle _handle;
    private readonly List<SafeFileHandle> _locks = new();
    private readonly IReadOnlyList<string> _volumes;
    private readonly IOperationLog _log;
    private readonly int _number;

    private WindowsPhysicalDisk(int number, SafeFileHandle handle, int sectorSize, ulong length, IReadOnlyList<string> volumes, IOperationLog log)
    {
        _number = number;
        _handle = handle;
        SectorSize = sectorSize;
        Length = length;
        _volumes = volumes;
        _log = log;
    }

    public int Number => _number;
    public override int SectorSize { get; }
    public override ulong Length { get; }

    public static WindowsPhysicalDisk Open(int number, bool write, IReadOnlyList<string> volumePaths, IOperationLog log)
    {
        Privileges.Enable();
        var handle = Native.Open($@"\\.\PhysicalDrive{number}", write, unbuffered: true);
        var length = Native.QueryLength(handle);
        var sector = Native.QuerySectorSize(handle);
        if (sector is not (512 or 4096))
            sector = 512;
        return new WindowsPhysicalDisk(number, handle, sector, length, volumePaths, log);
    }

    public override void Read(ulong offset, Span<byte> destination) =>
        Native.ReadAligned(_handle, SectorSize, Length, offset, destination);

    public override void Write(ulong offset, ReadOnlySpan<byte> source) =>
        Native.WriteAligned(_handle, SectorSize, Length, offset, source);

    public override void BeginCloneWrites(GptDisk gpt, CancellationToken cancellationToken)
    {
        GptCodec.Validate(this, gpt);
        cancellationToken.ThrowIfCancellationRequested();
        _log.Info($"Preparing target disk {_number} for a destructive write. This erases that disk.");
        Native.SetDiskAttributes(_handle, offline: false, readOnly: false);
        if (!Native.TrySetDiskAttributes(_handle, offline: true, readOnly: false, out var error))
            throw new OperationRejectedException($"Windows would not let Keelson take disk {_number} offline ({error}). Nothing was written. Close anything using that disk and try again.");
        Native.SetDiskAttributes(_handle, offline: false, readOnly: false);
        LockVolumes();
        DestructiveWritesStarted = true;
        InstallLayout(gpt);
        Native.SetDiskAttributes(_handle, offline: true, readOnly: false);
        GptCodec.Write(this, gpt);
        _log.Info($"Partition table committed on disk {_number}. Disk id {gpt.DiskId}.");
    }

    public override void EndCloneWrites()
    {
        ReleaseLocks();
        try
        {
            Native.SetDiskAttributes(_handle, offline: false, readOnly: false);
            Native.UpdateProperties(_handle);
            _log.Info($"Disk {_number} is back online.");
        }
        catch (Exception ex)
        {
            _log.Error($"Could not bring disk {_number} back online.", ex);
            throw;
        }
    }

    public override void Dispose()
    {
        ReleaseLocks();
        _handle.Dispose();
    }

    private void InstallLayout(GptDisk gpt)
    {
        var create = DriveLayoutImage.CreateDisk(gpt.DiskId);
        if (!Native.Control(_handle, ControlCodes.DiskCreateDisk, create, null, out _))
            Native.Throw($"Could not initialize the partition table on disk {_number}");
        var layout = DriveLayoutImage.Build(gpt);
        if (!Native.Control(_handle, ControlCodes.DiskSetDriveLayoutEx, layout, null, out _))
            Native.Throw($"Could not write the partition layout on disk {_number}");
        Native.UpdateProperties(_handle);
    }

    private void LockVolumes()
    {
        foreach (var path in _volumes.Where(path => !string.IsNullOrWhiteSpace(path)).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            SafeFileHandle handle;
            try
            {
                handle = Native.Open(path.TrimEnd('\\'), write: true, unbuffered: false);
            }
            catch (IOException ex)
            {
                ReleaseLocks();
                throw new OperationRejectedException($"Keelson could not open {path} on the target ({ex.Message}). Close programs using that disk. Nothing was written.");
            }

            try
            {
                if (!Native.Control(handle, ControlCodes.FsctlDismountVolume, null, null, out _)
                    || !Native.Control(handle, ControlCodes.FsctlLockVolume, null, null, out _))
                {
                    handle.Dispose();
                    ReleaseLocks();
                    throw new OperationRejectedException($"A volume on the target disk is in use ({path}). Close programs using it and try again. Nothing was written.");
                }
            }
            catch (OperationRejectedException)
            {
                throw;
            }
            catch (Exception)
            {
                handle.Dispose();
                ReleaseLocks();
                throw;
            }

            _locks.Add(handle);
        }
    }

    private void ReleaseLocks()
    {
        foreach (var handle in _locks)
        {
            try
            {
                Native.Control(handle, ControlCodes.FsctlUnlockVolume, null, null, out _);
            }
            catch
            {
                // Unlock is best-effort while the disk is being released.
            }

            handle.Dispose();
        }

        _locks.Clear();
    }
}

internal static class VolumeBitmapReader
{
    public static byte[] Read(SafeFileHandle volume)
    {
        var bits = new List<byte>(64 * 1024);
        long start = 0;
        var input = new byte[8];
        while (true)
        {
            System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(input, start);
            var output = new byte[1024 * 1024];
            var ok = Native.Control(volume, ControlCodes.FsctlGetVolumeBitmap, input, output, out _);
            var win32 = Marshal.GetLastWin32Error();
            if (!ok && win32 != 234)
                Native.Throw("Could not read the NTFS allocation bitmap");
            var bitmapBits = System.Buffers.Binary.BinaryPrimitives.ReadInt64LittleEndian(output.AsSpan(8));
            var capacity = (output.Length - 16) * 8;
            var take = (int)Math.Min(bitmapBits < 0 ? 0 : bitmapBits, capacity);
            var bytes = (take + 7) / 8;
            if (bytes > 0)
            {
                bits.AddRange(output.AsSpan(16, bytes).ToArray());
                start += take;
            }

            if (ok || take == 0 || start >= bitmapBits)
                break;
        }

        return bits.ToArray();
    }
}

internal static class VolumeLocator
{
    public static IReadOnlyList<(string Volume, int DiskNumber, ulong Offset, ulong Length)> Enumerate()
    {
        var found = new List<(string, int, ulong, ulong)>();
        var name = new char[80];
        var find = Native.FindFirstVolume(name, (uint)name.Length);
        if (find == new IntPtr(-1))
            return found;
        try
        {
            do
            {
                var volume = Trim(name);
                try
                {
                    using var handle = Native.Open(volume.TrimEnd('\\'), write: false, unbuffered: false);
                    var output = new byte[32 + 24 * 8];
                    if (!Native.Control(handle, ControlCodes.VolumeGetDiskExtents, null, output, out _))
                        continue;
                    var count = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(output);
                    if (count == 0)
                        continue;
                    var disk = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(output.AsSpan(8));
                    var offset = (ulong)System.Buffers.Binary.BinaryPrimitives.ReadInt64LittleEndian(output.AsSpan(16));
                    var length = (ulong)System.Buffers.Binary.BinaryPrimitives.ReadInt64LittleEndian(output.AsSpan(24));
                    found.Add((volume, disk, offset, length));
                }
                catch (IOException)
                {
                    // A volume can disappear while it is being enumerated.
                }
            }
            while (Native.FindNextVolume(find, name, (uint)name.Length));
        }
        finally
        {
            Native.FindVolumeClose(find);
        }

        return found;
    }

    public static (string Volume, ulong Length)? WaitFor(int diskNumber, ulong offset, TimeSpan timeout, IOperationLog log)
    {
        var until = DateTime.UtcNow + timeout;
        do
        {
            var match = Enumerate().FirstOrDefault(item => item.DiskNumber == diskNumber && item.Offset == offset);
            if (!string.IsNullOrEmpty(match.Volume))
                return (match.Volume, match.Length);
            Thread.Sleep(500);
        }
        while (DateTime.UtcNow < until);

        log.Warning($"No volume appeared for disk {diskNumber} at offset {offset}.");
        return null;
    }

    private static string Trim(char[] buffer)
    {
        var end = Array.IndexOf(buffer, '\0');
        return end < 0 ? new string(buffer) : new string(buffer, 0, end);
    }
}
