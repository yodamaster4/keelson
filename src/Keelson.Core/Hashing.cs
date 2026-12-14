namespace Keelson;

public static class Crc32
{
    private static readonly uint[] Table = CreateTable();

    public static uint Compute(ReadOnlySpan<byte> data)
    {
        uint crc = 0xFFFF_FFFFu;
        foreach (var value in data)
            crc = Table[(crc ^ value) & 0xFF] ^ (crc >> 8);
        return crc ^ 0xFFFF_FFFFu;
    }

    private static uint[] CreateTable()
    {
        var table = new uint[256];
        for (uint i = 0; i < table.Length; i++)
        {
            var crc = i;
            for (var bit = 0; bit < 8; bit++)
                crc = (crc & 1) == 1 ? 0xEDB8_8320u ^ (crc >> 1) : crc >> 1;
            table[i] = crc;
        }

        return table;
    }
}

/// <summary>Windows IOCTL and FSCTL control codes. The numeric tests lock these to the published values.</summary>
public static class ControlCodes
{
    public const uint MethodBuffered = 0;
    public const uint MethodNeither = 3;
    public const uint FileAnyAccess = 0;
    public const uint FileReadAccess = 1;
    public const uint FileWriteAccess = 2;
    public const uint FileReadWriteAccess = FileReadAccess | FileWriteAccess;
    public const uint DiskBase = 0x0000_0007;
    public const uint FileSystemBase = 0x0000_0009;
    public const uint VolumeBase = 0x0000_0056;

    public static uint CtlCode(uint deviceType, uint function, uint method, uint access) =>
        (deviceType << 16) | (access << 14) | (function << 2) | method;

    public static readonly uint DiskGetDriveGeometryEx = CtlCode(DiskBase, 0x0028, MethodBuffered, FileAnyAccess);
    public static readonly uint DiskGetLengthInfo = CtlCode(DiskBase, 0x0017, MethodBuffered, FileReadAccess);
    public static readonly uint DiskGetDriveLayoutEx = CtlCode(DiskBase, 0x0014, MethodBuffered, FileAnyAccess);
    public static readonly uint DiskSetDriveLayoutEx = CtlCode(DiskBase, 0x0015, MethodBuffered, FileReadWriteAccess);
    public static readonly uint DiskCreateDisk = CtlCode(DiskBase, 0x0016, MethodBuffered, FileReadWriteAccess);
    public static readonly uint DiskUpdateProperties = CtlCode(DiskBase, 0x0050, MethodBuffered, FileAnyAccess);
    public static readonly uint DiskSetDiskAttributes = CtlCode(DiskBase, 0x003D, MethodBuffered, FileReadWriteAccess);
    public static readonly uint VolumeGetDiskExtents = CtlCode(VolumeBase, 0, MethodBuffered, FileAnyAccess);
    public static readonly uint FsctlGetVolumeBitmap = CtlCode(FileSystemBase, 27, MethodNeither, FileAnyAccess);
    public static readonly uint FsctlLockVolume = CtlCode(FileSystemBase, 6, MethodBuffered, FileAnyAccess);
    public static readonly uint FsctlUnlockVolume = CtlCode(FileSystemBase, 7, MethodBuffered, FileAnyAccess);
    public static readonly uint FsctlDismountVolume = CtlCode(FileSystemBase, 8, MethodBuffered, FileAnyAccess);
    public static readonly uint FsctlExtendVolume = CtlCode(FileSystemBase, 60, MethodBuffered, FileAnyAccess);

    public const ulong DiskAttributeOffline = 0x1;
    public const ulong DiskAttributeReadOnly = 0x2;
}
