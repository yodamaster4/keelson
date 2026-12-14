using System.Management;

namespace Keelson.Windows;

internal static class ShadowCopies
{
    public static bool TryCreate(string volume, IOperationLog log, out string id, out string device, out string error)
    {
        id = "";
        device = "";
        try
        {
            var scope = new ManagementScope(@"\\.\root\cimv2");
            scope.Connect();
            using var cls = new ManagementClass(scope, new ManagementPath("Win32_ShadowCopy"), null);
            var input = cls.GetMethodParameters("Create");
            input["Volume"] = volume.EndsWith('\\') ? volume : volume + "\\";
            input["Context"] = "ClientAccessible";
            var output = cls.InvokeMethod("Create", input, null);
            var code = Convert.ToUInt32(output["ReturnValue"]);
            if (code != 0)
            {
                error = $"Volume Shadow Copy returned code {code} for {volume}.";
                return false;
            }

            id = output["ShadowID"]?.ToString() ?? "";
            if (string.IsNullOrWhiteSpace(id))
            {
                error = "Volume Shadow Copy did not return an id.";
                return false;
            }

            ShadowJournal.Add(id);
            using var searcher = new ManagementObjectSearcher(scope, new ObjectQuery($"SELECT DeviceObject FROM Win32_ShadowCopy WHERE ID = '{id.Replace("'", "", StringComparison.Ordinal)}'"));
            foreach (ManagementObject item in searcher.Get())
            {
                using (item)
                    device = item["DeviceObject"]?.ToString() ?? "";
            }

            if (string.IsNullOrWhiteSpace(device))
            {
                error = "The shadow copy was created but Windows did not return its device name.";
                return false;
            }

            log.Info($"Shadow copy {id} for {volume} at {device}.");
            error = "";
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    public static void Delete(string id, IOperationLog log)
    {
        try
        {
            var scope = new ManagementScope(@"\\.\root\cimv2");
            scope.Connect();
            using var searcher = new ManagementObjectSearcher(scope, new ObjectQuery($"SELECT * FROM Win32_ShadowCopy WHERE ID = '{id.Replace("'", "", StringComparison.Ordinal)}'"));
            foreach (ManagementObject item in searcher.Get())
            {
                using (item)
                    item.Delete();
            }

            ShadowJournal.Remove(id);
            log.Info($"Deleted shadow copy {id}.");
        }
        catch (Exception ex)
        {
            log.Warning($"Could not delete shadow copy {id}. {ex.Message} You can remove leftover copies with: vssadmin delete shadows /shadow={id}");
        }
    }
}

internal static class ShadowJournal
{
    private static readonly object Gate = new();

    public static void Cleanup(IOperationLog log)
    {
        foreach (var id in Read())
            ShadowCopies.Delete(id, log);
    }

    public static void Add(string id)
    {
        lock (Gate)
        {
            var ids = Read().ToList();
            if (!ids.Contains(id, StringComparer.OrdinalIgnoreCase))
                ids.Add(id);
            Write(ids);
        }
    }

    public static void Remove(string id)
    {
        lock (Gate)
            Write(Read().Where(item => !item.Equals(id, StringComparison.OrdinalIgnoreCase)));
    }

    private static IEnumerable<string> Read()
    {
        try
        {
            var path = PathOf();
            if (!File.Exists(path))
                return Array.Empty<string>();
            return File.ReadAllLines(path).Where(line => !string.IsNullOrWhiteSpace(line)).ToArray();
        }
        catch (Exception)
        {
            return Array.Empty<string>();
        }
    }

    private static void Write(IEnumerable<string> ids)
    {
        var path = PathOf();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllLines(path, ids);
    }

    private static string PathOf()
    {
        var root = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        if (string.IsNullOrWhiteSpace(root))
            root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(root, "Keelson", "shadows.txt");
    }
}

public sealed class WindowsSourceAccessor : ISourceVolumeAccessor
{
    private readonly BlockDevice _disk;
    private readonly Dictionary<int, string> _devices = new();
    private readonly List<string> _ids = new();
    private readonly IOperationLog _log;

    public WindowsSourceAccessor(DiskInfo source, BlockDevice disk, IOperationLog log, CancellationToken cancellationToken)
    {
        _disk = disk;
        _log = log;
        foreach (var partition in source.Partitions.Where(partition => partition.FileSystem == FileSystemKind.Ntfs && !string.IsNullOrWhiteSpace(partition.VolumePath)))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (ShadowCopies.TryCreate(partition.VolumePath!, log, out var id, out var device, out var error))
            {
                _ids.Add(id);
                _devices[partition.Number] = device;
            }
            else
            {
                log.Warning($"No shadow copy for {partition.Name} ({partition.VolumePath}): {error}");
            }
        }
    }

    public BlockDevice Open(PlannedPartition partition)
    {
        if (_devices.TryGetValue(partition.SourceNumber, out var device))
        {
            var handle = Native.Open(device, write: false, unbuffered: true);
            var length = Native.QueryLength(handle);
            var sector = Native.QuerySectorSize(handle);
            if (sector is not (512 or 4096))
                sector = 512;
            return new HandleView(handle, sector, length);
        }

        return new WindowDevice(_disk, partition.SourceOffset, partition.SourceLength);
    }

    public byte[]? ReadBitmap(PlannedPartition partition)
    {
        if (partition.FileSystem != FileSystemKind.Ntfs)
            return null;
        var path = _devices.TryGetValue(partition.SourceNumber, out var device)
            ? device
            : partition.VolumePath;
        if (string.IsNullOrWhiteSpace(path))
            return null;
        using var handle = Native.Open(path.TrimEnd('\\'), write: false, unbuffered: false);
        return VolumeBitmapReader.Read(handle);
    }

    public bool WasShadowed(PlannedPartition partition) => _devices.ContainsKey(partition.SourceNumber);

    public void Dispose()
    {
        foreach (var id in _ids)
            ShadowCopies.Delete(id, _log);
        _ids.Clear();
    }

    private sealed class HandleView : BlockDevice
    {
        private readonly Microsoft.Win32.SafeHandles.SafeFileHandle _handle;

        public HandleView(Microsoft.Win32.SafeHandles.SafeFileHandle handle, int sectorSize, ulong length)
        {
            _handle = handle;
            SectorSize = sectorSize == 0 ? 512 : sectorSize;
            Length = length;
        }

        public override int SectorSize { get; }
        public override ulong Length { get; }

        public override void Read(ulong offset, Span<byte> destination) =>
            Native.ReadAligned(_handle, SectorSize, Length, offset, destination);

        public override void Write(ulong offset, ReadOnlySpan<byte> source) =>
            throw new IOException("A shadow copy is read-only.");

        public override void Dispose() => _handle.Dispose();
    }
}
