using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Keelson.Windows;

internal static class Native
{
    public const uint GenericRead = 0x8000_0000;
    public const uint GenericWrite = 0x4000_0000;
    public const uint FileShareReadWrite = 0x1 | 0x2;
    public const uint OpenExisting = 3;
    public const uint FileFlagNoBuffering = 0x2000_0000;
    public const uint FileFlagWriteThrough = 0x8000_0000;
    public const uint FileFlagBackupSemantics = 0x0200_0000;

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool ReadFile(SafeFileHandle handle, IntPtr buffer, uint count, out uint read, IntPtr overlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool WriteFile(SafeFileHandle handle, IntPtr buffer, uint count, out uint written, IntPtr overlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool SetFilePointerEx(SafeFileHandle handle, long offset, out long newOffset, uint method);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool DeviceIoControl(SafeFileHandle handle, uint code, IntPtr input, uint inputSize, IntPtr output, uint outputSize, out uint returned, IntPtr overlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool GetDiskFreeSpace(string root, out uint sectorsPerCluster, out uint bytesPerSector, out uint freeClusters, out uint totalClusters);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern bool GetVolumePathName(string file, char[] buffer, uint length);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern bool GetVolumeNameForVolumeMountPoint(string mount, char[] buffer, uint length);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern IntPtr FindFirstVolume(char[] buffer, uint length);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern bool FindNextVolume(IntPtr find, char[] buffer, uint length);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool FindVolumeClose(IntPtr find);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern bool GetVolumePathNamesForVolumeName(string volume, char[] buffer, uint length, out uint returned);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern bool SetVolumeMountPoint(string mountPoint, string volumeName);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern bool DeleteVolumeMountPoint(string mountPoint);

    [DllImport("kernel32.dll")]
    public static extern uint GetLogicalDrives();

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool GetSystemPowerStatus(out SystemPowerStatus status);

    [DllImport("advapi32.dll", SetLastError = true)]
    public static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern bool LookupPrivilegeValue(string? system, string name, out Luid luid);

    [DllImport("advapi32.dll", SetLastError = true)]
    public static extern bool AdjustTokenPrivileges(IntPtr token, bool disableAll, ref TokenPrivileges privileges, uint length, IntPtr previous, IntPtr returned);

    [DllImport("kernel32.dll")]
    public static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool CloseHandle(IntPtr handle);

    [StructLayout(LayoutKind.Sequential)]
    public struct Luid
    {
        public uint Low;
        public int High;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct TokenPrivileges
    {
        public uint Count;
        public Luid Luid;
        public uint Attributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct SystemPowerStatus
    {
        public byte AcLineStatus;
        public byte BatteryFlag;
        public byte BatteryLifePercent;
        public byte SystemStatusFlag;
        public uint BatteryLifeTime;
        public uint BatteryFullLifeTime;
    }

    public static void Throw(string action)
    {
        var code = Marshal.GetLastWin32Error();
        throw new IOException($"{action} (Windows error {code}: {new Win32Exception(code).Message}).");
    }

    public static SafeFileHandle Open(string path, bool write, bool unbuffered)
    {
        var flags = FileFlagBackupSemantics;
        if (unbuffered)
            flags |= FileFlagNoBuffering | (write ? FileFlagWriteThrough : 0);
        var access = write ? GenericRead | GenericWrite : GenericRead;
        var handle = CreateFile(path, access, FileShareReadWrite, IntPtr.Zero, OpenExisting, flags, IntPtr.Zero);
        if (handle.IsInvalid)
            Throw($"Could not open {path}");
        return handle;
    }

    public static void ReadAligned(SafeFileHandle handle, int sectorSize, ulong diskLength, ulong offset, Span<byte> destination)
    {
        if (sectorSize <= 0 || offset % (ulong)sectorSize != 0 || destination.Length % sectorSize != 0)
            throw new ArgumentException("Disk reads must be a whole number of sectors.");
        if (offset + (ulong)destination.Length > diskLength)
            throw new IOException($"Read past the end of the disk at offset {offset}. The disk may have been disconnected.");
        unsafe
        {
            var buffer = Allocate(destination.Length);
            try
            {
                Seek(handle, offset, write: false);
                if (!ReadFile(handle, (IntPtr)buffer, (uint)destination.Length, out var read, IntPtr.Zero) || read != destination.Length)
                    Throw("Could not read the disk");
                new ReadOnlySpan<byte>(buffer, destination.Length).CopyTo(destination);
            }
            finally
            {
                NativeMemory.AlignedFree(buffer);
            }
        }
    }

    public static void WriteAligned(SafeFileHandle handle, int sectorSize, ulong diskLength, ulong offset, ReadOnlySpan<byte> source)
    {
        if (sectorSize <= 0 || offset % (ulong)sectorSize != 0 || source.Length % sectorSize != 0)
            throw new ArgumentException("Disk writes must be a whole number of sectors.");
        if (offset + (ulong)source.Length > diskLength)
            throw new IOException($"Write past the end of the disk at offset {offset}. The disk may have been disconnected.");
        unsafe
        {
            var buffer = Allocate(source.Length);
            try
            {
                source.CopyTo(new Span<byte>(buffer, source.Length));
                Seek(handle, offset, write: true);
                if (!WriteFile(handle, (IntPtr)buffer, (uint)source.Length, out var written, IntPtr.Zero) || written != source.Length)
                    Throw("Could not write the disk");
            }
            finally
            {
                NativeMemory.AlignedFree(buffer);
            }
        }
    }

    public static bool Control(SafeFileHandle handle, uint code, byte[]? input, byte[]? output, out uint returned)
    {
        var inPtr = IntPtr.Zero;
        var outPtr = IntPtr.Zero;
        try
        {
            if (input is { Length: > 0 })
            {
                inPtr = Marshal.AllocHGlobal(input.Length);
                Marshal.Copy(input, 0, inPtr, input.Length);
            }

            if (output is { Length: > 0 })
                outPtr = Marshal.AllocHGlobal(output.Length);
            var ok = DeviceIoControl(
                handle,
                code,
                inPtr,
                (uint)(input?.Length ?? 0),
                outPtr,
                (uint)(output?.Length ?? 0),
                out returned,
                IntPtr.Zero);
            if (ok && output is { Length: > 0 })
                Marshal.Copy(outPtr, output, 0, output.Length);
            return ok;
        }
        finally
        {
            if (inPtr != IntPtr.Zero)
                Marshal.FreeHGlobal(inPtr);
            if (outPtr != IntPtr.Zero)
                Marshal.FreeHGlobal(outPtr);
        }
    }

    public static ulong QueryLength(SafeFileHandle handle)
    {
        var output = new byte[8];
        if (!Control(handle, ControlCodes.DiskGetLengthInfo, null, output, out _))
            Throw("Could not read the disk length");
        return (ulong)System.Buffers.Binary.BinaryPrimitives.ReadInt64LittleEndian(output);
    }

    public static int QuerySectorSize(SafeFileHandle handle)
    {
        var output = new byte[256];
        if (!Control(handle, ControlCodes.DiskGetDriveGeometryEx, null, output, out _))
            return 512;
        // DISK_GEOMETRY.BytesPerSector follows Cylinders (8), MediaType (4), Tracks (4), SectorsPerTrack (4).
        return (int)System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(output.AsSpan(24));
    }

    public static void SetDiskAttributes(SafeFileHandle handle, bool offline, bool readOnly)
    {
        var buffer = new byte[40];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(buffer, 40);
        ulong attributes = 0;
        if (offline)
            attributes |= ControlCodes.DiskAttributeOffline;
        if (readOnly)
            attributes |= ControlCodes.DiskAttributeReadOnly;
        var mask = ControlCodes.DiskAttributeOffline | ControlCodes.DiskAttributeReadOnly;
        System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(buffer.AsSpan(8), attributes);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(buffer.AsSpan(16), mask);
        if (!Control(handle, ControlCodes.DiskSetDiskAttributes, buffer, null, out _))
            Throw(offline ? "Could not take the disk offline" : "Could not bring the disk online");
    }

    public static bool TrySetDiskAttributes(SafeFileHandle handle, bool offline, bool readOnly, out string error)
    {
        try
        {
            SetDiskAttributes(handle, offline, readOnly);
            error = "";
            return true;
        }
        catch (IOException ex)
        {
            error = ex.Message;
            return false;
        }
    }

    public static void UpdateProperties(SafeFileHandle handle)
    {
        Control(handle, ControlCodes.DiskUpdateProperties, null, null, out _);
    }

    private static unsafe void* Allocate(int size)
    {
        var rounded = (size + 4095) & ~4095;
        return NativeMemory.AlignedAlloc((nuint)rounded, 4096);
    }

    private static void Seek(SafeFileHandle handle, ulong offset, bool write)
    {
        if (!SetFilePointerEx(handle, (long)offset, out _, 0))
            Throw(write ? "Could not seek to write" : "Could not seek to read");
    }
}

internal static class Privileges
{
    private static bool _enabled;

    public static void Enable()
    {
        if (_enabled)
            return;
        Enable("SeBackupPrivilege");
        Enable("SeRestorePrivilege");
        Enable("SeManageVolumePrivilege");
        _enabled = true;
    }

    private static void Enable(string name)
    {
        if (!Native.OpenProcessToken(Native.GetCurrentProcess(), 0x0020 | 0x0008, out var token))
            Native.Throw("Could not open the process token");
        try
        {
            if (!Native.LookupPrivilegeValue(null, name, out var luid))
                Native.Throw($"Could not look up {name}");
            var privileges = new Native.TokenPrivileges { Count = 1, Luid = luid, Attributes = 0x2 };
            if (!Native.AdjustTokenPrivileges(token, false, ref privileges, 0, IntPtr.Zero, IntPtr.Zero))
                Native.Throw($"Could not enable {name}");
            var error = Marshal.GetLastWin32Error();
            if (error == 1300)
                throw new IOException($"Windows did not grant {name}. Keelson has to run as administrator.");
        }
        finally
        {
            Native.CloseHandle(token);
        }
    }
}
