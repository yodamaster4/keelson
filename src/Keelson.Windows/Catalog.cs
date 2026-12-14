using System.Management;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace Keelson.Windows;

public sealed class WindowsDiskCatalog
{
    public MachineSnapshot Scan()
    {
        string? privilegeError = null;
        try
        {
            Privileges.Enable();
        }
        catch (Exception ex)
        {
            privilegeError = ex.Message;
        }

        try
        {
            var snapshot = ScanStorage();
            if (privilegeError is null)
                return snapshot;
            var note = "Keelson could not enable backup privileges. The disk list was still read. " + privilegeError;
            return snapshot with { Notice = string.IsNullOrEmpty(snapshot.Notice) ? note : snapshot.Notice + " " + note };
        }
        catch (Exception storageError)
        {
            try
            {
                var snapshot = ScanWin32();
                var note = "Windows Storage management did not answer, so this list came from Win32_DiskDrive. " + storageError.Message;
                if (privilegeError is not null)
                    note += " Privileges: " + privilegeError;
                return snapshot with { Notice = note };
            }
            catch (Exception win32Error)
            {
                throw new IOException(
                    "Keelson could not list disks because Windows Management Instrumentation did not answer. " +
                    "Storage: " + storageError.Message + " Win32_DiskDrive: " + win32Error.Message +
                    (privilegeError is null ? "" : " Privileges: " + privilegeError),
                    win32Error);
            }
        }
    }

    private MachineSnapshot ScanStorage()
    {
        var encryptable = ReadBitLocker();
        var volumes = ReadVolumes();
        var buses = ReadBusTypes();
        var removable = ReadRemovable();
        var systemVolume = VolumeOf(Environment.SystemDirectory);
        var appVolume = VolumeOf(Environment.ProcessPath);
        var disks = new List<DiskInfo>();
        int? systemDisk = null;
        int? appDisk = null;

        try
        {
            using var searcher = new ManagementObjectSearcher(@"\\.\root\Microsoft\Windows\Storage", "SELECT * FROM MSFT_Disk");
            foreach (ManagementObject disk in searcher.Get())
            {
                using (disk)
                {
                    var number = (int)Wmi.U64(disk, "Number");
                    var model = Wmi.Text(disk, "FriendlyName");
                    var serial = Wmi.Text(disk, "SerialNumber");
                    var size = Wmi.U64(disk, "Size");
                    var sector = (int)Wmi.U64(disk, "LogicalSectorSize");
                    if (sector is not (512 or 4096))
                        sector = 512;
                    var style = Wmi.U64(disk, "PartitionStyle") switch
                    {
                        1 => PartitionTableKind.Mbr,
                        2 => PartitionTableKind.Gpt,
                        _ => PartitionTableKind.Raw
                    };
                    var partitions = ReadPartitions(number, volumes, encryptable, systemVolume);
                    var isSystem = Wmi.Bool(disk, "IsSystem") || Wmi.Bool(disk, "IsBoot") || partitions.Any(partition => partition.IsRunningSystemVolume);
                    if (isSystem)
                        systemDisk = number;
                    if (partitions.Any(partition => VolumeMatches(partition, appVolume)))
                        appDisk = number;
                    buses.TryGetValue(number, out var bus);
                    disks.Add(new DiskInfo
                    {
                        Number = number,
                        DevicePath = $@"\\.\PhysicalDrive{number}",
                        Model = model,
                        Serial = serial,
                        Location = Wmi.Text(disk, "Location"),
                        SizeBytes = size,
                        SectorSize = sector,
                        Bus = bus,
                        PartitionTable = style,
                        IsSystemDisk = isSystem,
                        IsRemovable = removable.Contains(number),
                        IsOffline = Wmi.Bool(disk, "IsOffline"),
                        IsReadOnly = Wmi.Bool(disk, "IsReadOnly"),
                        GptDiskId = TryReadDiskId(number, style),
                        Partitions = partitions
                    });
                }
            }
        }
        catch (Exception ex)
        {
            throw new IOException($"Keelson could not list disks. {ex.Message}", ex);
        }

        return new MachineSnapshot
        {
            Disks = disks.OrderBy(disk => disk.Number).ToArray(),
            SystemDiskNumber = systemDisk,
            ApplicationDiskNumber = appDisk,
            HasBattery = HasBattery(out var onAc),
            OnAcPower = onAc,
            FastStartupEnabled = FastStartup()
        };
    }

    public ulong? TryMeasureAllocatedEnd(PartitionInfo partition)
    {
        if (partition.FileSystem != FileSystemKind.Ntfs || string.IsNullOrWhiteSpace(partition.VolumePath))
            return null;
        try
        {
            Privileges.Enable();
            using var handle = Native.Open(partition.VolumePath.TrimEnd('\\'), write: false, unbuffered: false);
            var bootBytes = new byte[4096];
            var read = 0;
            var buffer = Marshal.AllocHGlobal(bootBytes.Length);
            try
            {
                if (!Native.ReadFile(handle, buffer, (uint)bootBytes.Length, out var got, IntPtr.Zero) || got < 512)
                    return null;
                Marshal.Copy(buffer, bootBytes, 0, (int)got);
                read = (int)got;
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }

            if (read < 512)
                return null;
            var boot = NtfsBootSector.Parse(bootBytes);
            if (!boot.IsValid || boot.BytesPerCluster == 0)
                return null;
            var bitmap = VolumeBitmapReader.Read(handle);
            var clusters = boot.VolumeLengthBytes / (ulong)boot.BytesPerCluster;
            return ClusterMap.AllocatedEnd(bitmap, boot.BytesPerCluster, clusters);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static List<PartitionInfo> ReadPartitions(int diskNumber, IReadOnlyList<VolumeRecord> volumes, IReadOnlyDictionary<string, BitLockerStatus> encryptable, string? systemVolume)
    {
        var partitions = new List<PartitionInfo>();
        using var searcher = new ManagementObjectSearcher(@"\\.\root\Microsoft\Windows\Storage", $"SELECT * FROM MSFT_Partition WHERE DiskNumber = {diskNumber}");
        foreach (ManagementObject partition in searcher.Get())
        {
            using (partition)
            {
                var offset = Wmi.U64(partition, "Offset");
                var length = Wmi.U64(partition, "Size");
                var letter = Wmi.Letter(partition, "DriveLetter");
                var paths = Wmi.Strings(partition, "AccessPaths");
                var volumePath = paths.FirstOrDefault(path => path.StartsWith(@"\\?\Volume{", StringComparison.OrdinalIgnoreCase));
                var volume = volumes.FirstOrDefault(item =>
                    (letter is not null && string.Equals(item.Letter, letter, StringComparison.OrdinalIgnoreCase))
                    || (volumePath is not null && string.Equals(item.Path, volumePath, StringComparison.OrdinalIgnoreCase)));
                var typeText = Wmi.Text(partition, "GptType");
                Guid.TryParse(typeText, out var typeId);
                Guid.TryParse(Wmi.Text(partition, "Guid"), out var unique);
                var containsWindows = WindowsInstall.Contains(letter, volumePath, File.Exists);
                var isSystemVolume = VolumeMatches(letter, volumePath, systemVolume);
                var bitlocker = BitLockerStatus.NotEncrypted;
                if (volumePath is not null && encryptable.TryGetValue(volumePath, out var byPath))
                    bitlocker = byPath;
                else if (letter is not null && encryptable.TryGetValue(letter, out var byLetter))
                    bitlocker = byLetter;
                else if (encryptable.TryGetValue("*", out _))
                    bitlocker = BitLockerStatus.Unknown;

                var info = new PartitionInfo
                {
                    Number = (int)Wmi.U64(partition, "PartitionNumber"),
                    OffsetBytes = offset,
                    LengthBytes = length,
                    TypeId = typeId,
                    UniqueId = unique,
                    DriveLetter = letter,
                    VolumePath = volumePath ?? volume?.Path,
                    FileSystem = ParseFileSystem(volume?.FileSystem),
                    Label = volume?.Label,
                    VolumeBytes = volume?.Size,
                    FreeBytes = volume?.Free,
                    ContainsWindows = containsWindows,
                    IsRunningSystemVolume = isSystemVolume,
                    BitLocker = bitlocker
                };
                partitions.Add(info with { Role = PartitionClassifier.Classify(info), Name = PartitionClassifier.DisplayName(info) });
            }
        }

        return WindowsInstall.WithRunningSystemMarked(partitions.OrderBy(partition => partition.OffsetBytes).ToList()).ToList();
    }

    private static Dictionary<int, BusKind> ReadBusTypes()
    {
        var map = new Dictionary<int, BusKind>();
        try
        {
            using var searcher = new ManagementObjectSearcher(@"\\.\root\Microsoft\Windows\Storage", "SELECT DeviceId, BusType FROM MSFT_PhysicalDisk");
            foreach (ManagementObject disk in searcher.Get())
            {
                using (disk)
                {
                    if (int.TryParse(Wmi.Text(disk, "DeviceId"), out var number))
                        map[number] = MapBus((int)Wmi.U64(disk, "BusType"));
                }
            }
        }
        catch (Exception)
        {
            // Bus type is descriptive. The copy can continue without it.
        }

        return map;
    }

    private static HashSet<int> ReadRemovable()
    {
        var set = new HashSet<int>();
        try
        {
            using var searcher = new ManagementObjectSearcher(@"\\.\root\cimv2", "SELECT Index, MediaType FROM Win32_DiskDrive");
            foreach (ManagementObject disk in searcher.Get())
            {
                using (disk)
                {
                    if (Wmi.Text(disk, "MediaType").Contains("Removable", StringComparison.OrdinalIgnoreCase))
                        set.Add((int)Wmi.U64(disk, "Index"));
                }
            }
        }
        catch (Exception)
        {
            // Removable is only a label in the list.
        }

        return set;
    }

    private static Dictionary<string, BitLockerStatus> ReadBitLocker()
    {
        var map = new Dictionary<string, BitLockerStatus>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var searcher = new ManagementObjectSearcher(@"\\.\root\cimv2\Security\MicrosoftVolumeEncryption", "SELECT DriveLetter, DeviceID, ConversionStatus FROM Win32_EncryptableVolume");
            foreach (ManagementObject volume in searcher.Get())
            {
                using (volume)
                {
                    var status = MapBitLocker((int)Wmi.U64(volume, "ConversionStatus"));
                    var letter = Wmi.Text(volume, "DriveLetter");
                    var device = Wmi.Text(volume, "DeviceID");
                    if (!string.IsNullOrWhiteSpace(letter))
                        map[letter.TrimEnd('\\')] = status;
                    if (!string.IsNullOrWhiteSpace(device))
                        map[device] = status;
                }
            }
        }
        catch (Exception)
        {
            map["*"] = BitLockerStatus.Unknown;
        }

        return map;
    }

    private static List<VolumeRecord> ReadVolumes()
    {
        var list = new List<VolumeRecord>();
        try
        {
            using var searcher = new ManagementObjectSearcher(@"\\.\root\Microsoft\Windows\Storage", "SELECT DriveLetter, FileSystem, FileSystemLabel, Size, SizeRemaining, Path FROM MSFT_Volume");
            foreach (ManagementObject volume in searcher.Get())
            {
                using (volume)
                {
                    var letter = Wmi.Letter(volume, "DriveLetter");
                    var size = Wmi.U64(volume, "Size");
                    var remaining = Wmi.U64(volume, "SizeRemaining");
                    list.Add(new VolumeRecord(letter, Wmi.Text(volume, "Path"), Wmi.Text(volume, "FileSystem"), Wmi.Text(volume, "FileSystemLabel"), size, size >= remaining ? size - remaining : null, remaining));
                }
            }
        }
        catch (Exception)
        {
            // Partition sizes still come from MSFT_Partition when volume details are unavailable.
        }

        return list;
    }

    private static Guid? TryReadDiskId(int number, PartitionTableKind style)
    {
        if (style != PartitionTableKind.Gpt)
            return null;
        try
        {
            using var disk = WindowsPhysicalDisk.Open(number, write: false, Array.Empty<string>(), new QuietLog());
            return GptCodec.Read(disk).DiskId;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static string? VolumeOf(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return null;
        var mount = new char[260];
        if (!Native.GetVolumePathName(path, mount, (uint)mount.Length))
            return null;
        var root = Trim(mount);
        if (string.IsNullOrEmpty(root))
            return null;
        if (!root.EndsWith('\\'))
            root += "\\";
        var name = new char[80];
        return Native.GetVolumeNameForVolumeMountPoint(root, name, (uint)name.Length) ? Trim(name) : root;
    }

    private static bool VolumeMatches(PartitionInfo partition, string? volume) =>
        VolumeMatches(partition.DriveLetter, partition.VolumePath, volume);

    private static bool VolumeMatches(string? letter, string? volumePath, string? volume)
    {
        if (string.IsNullOrWhiteSpace(volume))
            return false;
        if (volumePath is not null && string.Equals(volumePath, volume, StringComparison.OrdinalIgnoreCase))
            return true;
        if (letter is not null && volume.StartsWith(letter, StringComparison.OrdinalIgnoreCase))
            return true;
        return false;
    }

    private static bool HasBattery(out bool onAc)
    {
        onAc = true;
        if (!Native.GetSystemPowerStatus(out var status))
            return false;
        onAc = status.AcLineStatus != 0;
        return (status.BatteryFlag & 128) == 0;
    }

    private static bool FastStartup()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Session Manager\Power");
            return key?.GetValue("HiberbootEnabled") is int value && value != 0;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static FileSystemKind ParseFileSystem(string? text) => text?.ToUpperInvariant() switch
    {
        "NTFS" => FileSystemKind.Ntfs,
        "FAT32" => FileSystemKind.Fat32,
        "FAT" => FileSystemKind.Fat16,
        "EXFAT" => FileSystemKind.ExFat,
        "REFS" => FileSystemKind.Refs,
        null or "" => FileSystemKind.Unknown,
        _ => FileSystemKind.Unknown
    };

    private static BusKind MapBus(int value) => value switch
    {
        3 or 11 => BusKind.Sata,
        7 => BusKind.Usb,
        8 => BusKind.Raid,
        10 => BusKind.Sas,
        17 => BusKind.Nvme,
        14 or 15 => BusKind.Virtual,
        16 => BusKind.StorageSpaces,
        1 => BusKind.Scsi,
        2 or 4 => BusKind.Ata,
        12 or 13 => BusKind.Sd,
        _ => BusKind.Unknown
    };

    private static BitLockerStatus MapBitLocker(int status) => status switch
    {
        0 => BitLockerStatus.NotEncrypted,
        1 or 4 => BitLockerStatus.Encrypted,
        2 => BitLockerStatus.EncryptionInProgress,
        3 or 5 => BitLockerStatus.DecryptionInProgress,
        _ => BitLockerStatus.Unknown
    };

    private static string Trim(char[] buffer)
    {
        var end = Array.IndexOf(buffer, '\0');
        return end < 0 ? new string(buffer) : new string(buffer, 0, end);
    }

    private sealed record VolumeRecord(string? Letter, string Path, string FileSystem, string Label, ulong Size, ulong? Used, ulong? Free);

    private MachineSnapshot ScanWin32()
    {
        var encryptable = ReadBitLocker();
        var systemVolume = VolumeOf(Environment.SystemDirectory);
        var appVolume = VolumeOf(Environment.ProcessPath);
        var volumes = new Dictionary<string, (string FileSystem, string Label, ulong Size, ulong Free)>(StringComparer.OrdinalIgnoreCase);
        using (var logical = new ManagementObjectSearcher(@"\\.\root\cimv2", "SELECT DeviceID, FileSystem, VolumeName, Size, FreeSpace FROM Win32_LogicalDisk"))
        {
            foreach (ManagementObject disk in logical.Get())
            {
                using (disk)
                {
                    var id = NormalizeLetter(Wmi.Text(disk, "DeviceID"));
                    if (id is not null)
                        volumes[id] = (Wmi.Text(disk, "FileSystem"), Wmi.Text(disk, "VolumeName"), Wmi.U64(disk, "Size"), Wmi.U64(disk, "FreeSpace"));
                }
            }
        }

        var partitionLetters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        using (var links = new ManagementObjectSearcher(@"\\.\root\cimv2", "SELECT Antecedent, Dependent FROM Win32_LogicalDiskToPartition"))
        {
            foreach (ManagementObject link in links.Get())
            {
                using (link)
                {
                    var partition = Quoted(Wmi.Text(link, "Antecedent"));
                    var letter = NormalizeLetter(Quoted(Wmi.Text(link, "Dependent")));
                    if (partition.Length > 0 && letter is not null)
                        partitionLetters[partition] = letter;
                }
            }
        }

        var partitions = new List<(int Disk, PartitionInfo Info)>();
        using (var query = new ManagementObjectSearcher(@"\\.\root\cimv2", "SELECT DiskIndex, Index, DeviceID, StartingOffset, Size, Type FROM Win32_DiskPartition"))
        {
            foreach (ManagementObject partition in query.Get())
            {
                using (partition)
                {
                    var diskIndex = (int)Wmi.U64(partition, "DiskIndex");
                    var deviceId = Wmi.Text(partition, "DeviceID");
                    var letter = partitionLetters.TryGetValue(deviceId, out var found) ? found : null;
                    volumes.TryGetValue(letter ?? "", out var logicalDisk);
                    var type = Wmi.Text(partition, "Type");
                    var info = new PartitionInfo
                    {
                        Number = (int)Wmi.U64(partition, "Index"),
                        OffsetBytes = Wmi.U64(partition, "StartingOffset"),
                        LengthBytes = Wmi.U64(partition, "Size"),
                        DriveLetter = letter,
                        FileSystem = ParseFileSystem(logicalDisk.FileSystem),
                        Label = string.IsNullOrWhiteSpace(logicalDisk.Label) ? null : logicalDisk.Label,
                        VolumeBytes = letter is null ? null : logicalDisk.Size,
                        FreeBytes = letter is null ? null : logicalDisk.Free,
                        ContainsWindows = WindowsInstall.Contains(letter, null, File.Exists),
                        IsRunningSystemVolume = VolumeMatches(letter, null, systemVolume),
                        BitLocker = BitLockerFor(letter, null, encryptable),
                        Name = type
                    };
                    var classified = info with
                    {
                        Role = PartitionClassifier.Classify(info),
                        Name = string.IsNullOrWhiteSpace(type) ? PartitionClassifier.DisplayName(info) : type
                    };
                    partitions.Add((diskIndex, classified));
                }
            }
        }

        var disks = new List<DiskInfo>();
        int? systemDisk = null;
        int? appDisk = null;
        using var drives = new ManagementObjectSearcher(@"\\.\root\cimv2", "SELECT Index, Model, Size, InterfaceType, SerialNumber, MediaType FROM Win32_DiskDrive");
        foreach (ManagementObject drive in drives.Get())
        {
            using (drive)
            {
                var number = (int)Wmi.U64(drive, "Index");
                var parts = WindowsInstall.WithRunningSystemMarked(
                    partitions.Where(item => item.Disk == number).Select(item => item.Info).OrderBy(item => item.OffsetBytes).ToArray()).ToArray();
                var system = parts.Any(partition => partition.IsRunningSystemVolume);
                if (system)
                    systemDisk = number;
                if (parts.Any(partition => VolumeMatches(partition, appVolume)))
                    appDisk = number;
                var media = Wmi.Text(drive, "MediaType");
                var iface = Wmi.Text(drive, "InterfaceType");
                disks.Add(new DiskInfo
                {
                    Number = number,
                    DevicePath = $@"\\.\PhysicalDrive{number}",
                    Model = Wmi.Text(drive, "Model"),
                    Serial = Wmi.Text(drive, "SerialNumber"),
                    SizeBytes = Wmi.U64(drive, "Size"),
                    SectorSize = 512,
                    Bus = iface.Contains("USB", StringComparison.OrdinalIgnoreCase) ? BusKind.Usb : BusKind.Unknown,
                    PartitionTable = parts.Any(partition => partition.Name.Contains("GPT", StringComparison.OrdinalIgnoreCase)) ? PartitionTableKind.Gpt : PartitionTableKind.Unknown,
                    IsSystemDisk = system,
                    IsRemovable = media.Contains("Removable", StringComparison.OrdinalIgnoreCase) || iface.Contains("USB", StringComparison.OrdinalIgnoreCase),
                    Partitions = parts,
                    Problem = ""
                });
            }
        }

        if (disks.Count == 0)
            throw new IOException("Win32_DiskDrive returned no disks.");

        return new MachineSnapshot
        {
            Disks = disks.OrderBy(disk => disk.Number).ToArray(),
            SystemDiskNumber = systemDisk,
            ApplicationDiskNumber = appDisk,
            HasBattery = HasBattery(out var onAc),
            OnAcPower = onAc,
            FastStartupEnabled = FastStartup(),
            Notice = "Listed with Win32_DiskDrive."
        };
    }

    private static string? NormalizeLetter(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        var trimmed = value.Trim().TrimEnd('\\');
        if (trimmed.Length >= 2 && trimmed[1] == ':')
            return char.ToUpperInvariant(trimmed[0]) + ":";
        if (trimmed.Length == 1 && char.IsLetter(trimmed[0]))
            return char.ToUpperInvariant(trimmed[0]) + ":";
        return null;
    }

    private static string Quoted(string path)
    {
        var first = path.IndexOf('"');
        if (first < 0)
            return "";
        var second = path.IndexOf('"', first + 1);
        return second < 0 ? "" : path.Substring(first + 1, second - first - 1);
    }

    private static BitLockerStatus BitLockerFor(string? letter, string? volumePath, IReadOnlyDictionary<string, BitLockerStatus> encryptable)
    {
        if (volumePath is not null && encryptable.TryGetValue(volumePath, out var byPath))
            return byPath;
        if (letter is not null && encryptable.TryGetValue(letter.TrimEnd('\\'), out var byLetter))
            return byLetter;
        if (encryptable.ContainsKey("*"))
            return BitLockerStatus.Unknown;
        return BitLockerStatus.NotEncrypted;
    }

    private sealed class QuietLog : IOperationLog
    {
        public string FilePath => "";
        public void Info(string message) { }
        public void Warning(string message) { }
        public void Error(string message, Exception? exception = null) { }
    }
}

internal static class Wmi
{
    public static object? Value(ManagementBaseObject item, string name)
    {
        foreach (var property in item.Properties)
        {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
                return property.Value;
        }

        return null;
    }

    public static string Text(ManagementBaseObject item, string name) => Value(item, name)?.ToString()?.Trim() ?? "";

    public static ulong U64(ManagementBaseObject item, string name) => Value(item, name) switch
    {
        null => 0,
        ulong value => value,
        long value => (ulong)value,
        uint value => value,
        int value => (ulong)value,
        ushort value => value,
        short value => (ulong)value,
        string text when ulong.TryParse(text, out var parsed) => parsed,
        _ => 0
    };

    public static bool Bool(ManagementBaseObject item, string name) => Value(item, name) is bool value && value;

    public static string? Letter(ManagementBaseObject item, string name)
    {
        var value = Value(item, name);
        var letter = value switch
        {
            char character => character,
            ushort number => (char)number,
            string text when text.Length > 0 => text[0],
            _ => '\0'
        };
        return letter is >= 'A' and <= 'Z' or >= 'a' and <= 'z' ? char.ToUpperInvariant(letter) + ":" : null;
    }

    public static IReadOnlyList<string> Strings(ManagementBaseObject item, string name) => Value(item, name) switch
    {
        string[] values => values,
        string value => new[] { value },
        _ => Array.Empty<string>()
    };
}
