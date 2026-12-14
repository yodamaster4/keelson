using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;

namespace Keelson;

public sealed class ImagePartitionRecord
{
    public int Number { get; set; }
    public ulong SourceOffset { get; set; }
    public ulong Length { get; set; }
    public ulong FilesystemBytes { get; set; }
    public ulong HighestUsedExclusive { get; set; }
    public string Name { get; set; } = "";
    public string TypeId { get; set; } = "";
    public ulong Attributes { get; set; }
    public string FileSystem { get; set; } = "";
    public string Role { get; set; } = "";
    public bool ContainsWindows { get; set; }
    public bool UsedClustersOnly { get; set; }
    public string? DriveLetter { get; set; }
    public ulong? VolumeBytes { get; set; }
    public ulong? FreeBytes { get; set; }
    public string? BootSectorBase64 { get; set; }
}

public sealed class ImageMetadata
{
    public string Product { get; set; } = "Keelson";
    public int Format { get; set; } = 1;
    public int SectorSize { get; set; }
    public ulong SourceDiskSize { get; set; }
    public string SourceModel { get; set; } = "";
    public string SourceSerial { get; set; } = "";
    public List<ImagePartitionRecord> Partitions { get; set; } = new();
}

public sealed record ImageExtent(int PartitionNumber, ulong Offset, ulong Length);

public sealed record ImageInspection(
    ImageMetadata Metadata,
    IReadOnlyList<ImageExtent> Extents,
    IReadOnlyDictionary<int, byte[]> BootSectors,
    IReadOnlyDictionary<int, byte[]> MftHeads);

public static class DiskImage
{
    public static ReadOnlySpan<byte> Magic => "KEELSON1"u8;
    public static ReadOnlySpan<byte> FooterMagic => "KEELEND1"u8;
    public const int Version = 1;
    public const int FlagDeflate = 1;
    public const int MaxChunk = 16 * 1024 * 1024;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false
    };

    public static ImageMetadata ReadMetadata(string path)
    {
        using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        return ReadMetadata(stream);
    }

    public static ImageMetadata ReadMetadata(Stream stream)
    {
        var header = ReadHeader(stream, out _, out _);
        return header;
    }

    public static ImageInspection Inspect(string path)
    {
        using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        return Inspect(stream);
    }

    public static ImageInspection Inspect(Stream stream)
    {
        var metadata = ReadHeader(stream, out var flags, out var headerLength);
        var compressed = (flags & FlagDeflate) != 0;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var extents = new List<ImageExtent>();
        var boots = new Dictionary<int, byte[]>();
        var mft = new Dictionary<int, byte[]>();
        var mftWindows = new Dictionary<int, (ulong Offset, int Length)>();
        ulong uncompressed = 0;
        var stored = 0L;

        while (true)
        {
            var index = ReadInt(stream);
            stored += 4;
            if (index < 0)
                break;
            var offset = ReadULong(stream);
            var uncompressedLength = ReadInt(stream);
            var storedLength = ReadInt(stream);
            stored += 8 + 4 + 4;
            if (uncompressedLength is < 0 or > MaxChunk || storedLength is < 0 or > MaxChunk)
                throw new ImageFormatException("The image contains a chunk Keelson will not read. It may be damaged or not a Keelson image.");
            var storedBytes = new byte[storedLength];
            ReadExact(stream, storedBytes);
            stored += storedLength;
            var payload = compressed ? Inflate(storedBytes, uncompressedLength) : storedBytes;
            if (!compressed && storedLength != uncompressedLength)
                throw new ImageFormatException("The image chunk size does not match its header.");
            if (payload.Length != uncompressedLength)
                throw new ImageFormatException("The image expanded to an unexpected size. It is damaged.");

            var framing = new byte[16];
            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(framing.AsSpan(0), index);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(framing.AsSpan(4), offset);
            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(framing.AsSpan(12), uncompressedLength);
            hash.AppendData(framing);
            hash.AppendData(payload);
            uncompressed += (ulong)payload.Length;
            extents.Add(new ImageExtent(index, offset, (ulong)payload.Length));

            if (offset == 0 && payload.Length >= 512 && !boots.ContainsKey(index))
            {
                boots[index] = payload.AsSpan(0, 512).ToArray();
                var boot = NtfsBootSector.Parse(boots[index]);
                if (boot.IsValid && boot.FileRecordSize is >= 512 and <= 65536)
                {
                    var length = boot.FileRecordSize * 8;
                    var at = boot.MftLcn * (ulong)boot.BytesPerCluster;
                    mftWindows[index] = (at, length);
                    mft[index] = new byte[length];
                }
            }

            if (mftWindows.TryGetValue(index, out var window))
                CopyOverlap(mft[index], window.Offset, offset, payload);
        }

        var footer = new byte[56];
        ReadExact(stream, footer);
        if (!footer.AsSpan(0, 8).SequenceEqual(FooterMagic))
            throw new ImageFormatException("The image is missing its end marker. It is incomplete or damaged.");
        var expected = footer.AsSpan(8, 32);
        var actual = hash.GetHashAndReset();
        if (!expected.SequenceEqual(actual))
            throw new ImageFormatException("The image hash does not match. The file is damaged and Keelson will not restore it.");
        var footerUncompressed = System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(footer.AsSpan(40));
        if (footerUncompressed != uncompressed)
            throw new ImageFormatException("The image length does not match its end marker.");

        _ = headerLength;
        _ = stored;
        return new ImageInspection(metadata, extents, boots, mft);
    }

    public static DiskImageBuilder Create(Stream stream, ImageMetadata metadata, bool compress)
    {
        metadata.Product = "Keelson";
        metadata.Format = Version;
        return new DiskImageBuilder(stream, metadata, compress);
    }

    public static DiskInfo ToSourceDisk(ImageMetadata metadata)
    {
        var partitions = new List<PartitionInfo>();
        foreach (var partition in metadata.Partitions)
        {
            if (!Guid.TryParse(partition.TypeId, out var typeId))
                typeId = GptTypes.BasicData;
            if (!Enum.TryParse<FileSystemKind>(partition.FileSystem, out var fileSystem))
                fileSystem = FileSystemKind.Unknown;
            if (!Enum.TryParse<PartitionRole>(partition.Role, out var role))
                role = PartitionRole.Unknown;
            ulong? free = null;
            if (partition.VolumeBytes is ulong size && partition.HighestUsedExclusive <= size)
                free = size - partition.HighestUsedExclusive;
            partitions.Add(new PartitionInfo
            {
                Number = partition.Number,
                OffsetBytes = partition.SourceOffset,
                LengthBytes = partition.Length,
                TypeId = typeId,
                Name = partition.Name,
                Attributes = partition.Attributes,
                FileSystem = fileSystem,
                Role = role,
                ContainsWindows = partition.ContainsWindows,
                DriveLetter = partition.DriveLetter,
                VolumeBytes = partition.VolumeBytes ?? partition.FilesystemBytes,
                FreeBytes = partition.FreeBytes ?? free
            });
        }

        return new DiskInfo
        {
            Number = -1,
            Model = metadata.SourceModel,
            Serial = metadata.SourceSerial,
            SizeBytes = metadata.SourceDiskSize,
            SectorSize = metadata.SectorSize,
            PartitionTable = PartitionTableKind.Gpt,
            Partitions = partitions
        };
    }

    private static ImageMetadata ReadHeader(Stream stream, out int flags, out int headerLength)
    {
        var prefix = new byte[96];
        ReadExact(stream, prefix);
        if (!prefix.AsSpan(0, 8).SequenceEqual(Magic))
            throw new ImageFormatException("This file is not a Keelson disk image.");
        var version = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(prefix.AsSpan(8));
        if (version != Version)
            throw new ImageFormatException($"This image uses format version {version}, which this version of Keelson does not read.");
        flags = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(prefix.AsSpan(12));
        headerLength = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(prefix.AsSpan(20));
        var jsonLength = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(prefix.AsSpan(80));
        if (headerLength < 96 || jsonLength < 2 || 96 + jsonLength > headerLength)
            throw new ImageFormatException("The image header is damaged.");
        var rest = new byte[headerLength - 96];
        ReadExact(stream, rest);
        var json = System.Text.Encoding.UTF8.GetString(rest, 0, jsonLength);
        var metadata = JsonSerializer.Deserialize<ImageMetadata>(json, JsonOptions)
            ?? throw new ImageFormatException("The image header could not be read.");
        if (!string.Equals(metadata.Product, "Keelson", StringComparison.Ordinal) || metadata.Format != Version)
            throw new ImageFormatException("This file is not a Keelson disk image.");
        return metadata;
    }

    internal static byte[] Inflate(byte[] stored, int expected)
    {
        try
        {
            using var input = new MemoryStream(stored, writable: false);
            using var deflate = new DeflateStream(input, CompressionMode.Decompress);
            var output = new byte[expected];
            var read = 0;
            while (read < expected)
            {
                var got = deflate.Read(output, read, expected - read);
                if (got == 0)
                    break;
                read += got;
            }

            if (read != expected)
                throw new ImageFormatException("The compressed image ended early.");
            return output;
        }
        catch (InvalidDataException)
        {
            throw new ImageFormatException("The compressed image could not be read. It is damaged.");
        }
    }

    internal static byte[] Deflate(ReadOnlySpan<byte> data)
    {
        using var output = new MemoryStream();
        using (var deflate = new DeflateStream(output, CompressionLevel.Optimal, leaveOpen: true))
            deflate.Write(data);
        return output.ToArray();
    }

    private static void CopyOverlap(byte[] destination, ulong windowOffset, ulong chunkOffset, byte[] payload)
    {
        var windowEnd = windowOffset + (ulong)destination.Length;
        var chunkEnd = chunkOffset + (ulong)payload.Length;
        var start = Math.Max(windowOffset, chunkOffset);
        var end = Math.Min(windowEnd, chunkEnd);
        if (end <= start)
            return;
        var count = (int)(end - start);
        Buffer.BlockCopy(payload, (int)(start - chunkOffset), destination, (int)(start - windowOffset), count);
    }

    internal static void ReadExact(Stream stream, Span<byte> buffer)
    {
        var read = 0;
        while (read < buffer.Length)
        {
            var got = stream.Read(buffer[read..]);
            if (got == 0)
                throw new ImageFormatException("The image ended early. It is incomplete or damaged.");
            read += got;
        }
    }

    private static int ReadInt(Stream stream)
    {
        Span<byte> bytes = stackalloc byte[4];
        ReadExact(stream, bytes);
        return System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(bytes);
    }

    private static ulong ReadULong(Stream stream)
    {
        Span<byte> bytes = stackalloc byte[8];
        ReadExact(stream, bytes);
        return System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(bytes);
    }

    internal static void WriteInt(Stream stream, int value)
    {
        Span<byte> bytes = stackalloc byte[4];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(bytes, value);
        stream.Write(bytes);
    }

    internal static void WriteULong(Stream stream, ulong value)
    {
        Span<byte> bytes = stackalloc byte[8];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(bytes, value);
        stream.Write(bytes);
    }
}

public sealed class DiskImageBuilder : IDisposable
{
    private readonly Stream _stream;
    private readonly ImageMetadata _metadata;
    private readonly bool _compress;
    private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    private readonly int _headerLength;
    private readonly long _payloadStart;
    private ulong _uncompressed;
    private bool _completed;

    public DiskImageBuilder(Stream stream, ImageMetadata metadata, bool compress)
    {
        _stream = stream;
        _metadata = metadata;
        _compress = compress;
        var json = JsonSerializer.SerializeToUtf8Bytes(metadata, new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase
        });
        _headerLength = (int)SectorIo.AlignUp((ulong)(96 + json.Length), 4096);
        var header = new byte[_headerLength];
        DiskImage.Magic.ToArray().CopyTo(header, 0);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(8), DiskImage.Version);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(12), compress ? DiskImage.FlagDeflate : 0);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(16), metadata.SectorSize);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(20), _headerLength);
        System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(header.AsSpan(24), DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(80), json.Length);
        json.CopyTo(header.AsSpan(96));
        _stream.Write(header);
        _payloadStart = _stream.Position;
    }

    public void WriteChunk(int partitionNumber, ulong offset, ReadOnlySpan<byte> data)
    {
        if (_completed)
            throw new InvalidOperationException("The image is already finished.");
        if (data.Length == 0 || data.Length > DiskImage.MaxChunk)
            throw new ArgumentOutOfRangeException(nameof(data));
        var stored = _compress ? DiskImage.Deflate(data) : data.ToArray();
        var framing = new byte[16];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(framing.AsSpan(0), partitionNumber);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(framing.AsSpan(4), offset);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(framing.AsSpan(12), data.Length);
        _hash.AppendData(framing);
        _hash.AppendData(data);
        DiskImage.WriteInt(_stream, partitionNumber);
        DiskImage.WriteULong(_stream, offset);
        DiskImage.WriteInt(_stream, data.Length);
        DiskImage.WriteInt(_stream, stored.Length);
        _stream.Write(stored);
        _uncompressed += (ulong)data.Length;
    }

    public void Complete()
    {
        if (_completed)
            return;
        DiskImage.WriteInt(_stream, -1);
        var hash = _hash.GetHashAndReset();
        var storedLength = _stream.Position - _payloadStart;
        _stream.Write(DiskImage.FooterMagic);
        _stream.Write(hash);
        DiskImage.WriteULong(_stream, _uncompressed);
        DiskImage.WriteULong(_stream, (ulong)storedLength);
        _stream.Flush();
        _stream.Position = 0x20;
        DiskImage.WriteULong(_stream, _uncompressed);
        DiskImage.WriteULong(_stream, (ulong)storedLength);
        _stream.Position = 0x30;
        _stream.Write(hash);
        _stream.Flush();
        _completed = true;
    }

    public void Dispose() => _hash.Dispose();
}

public sealed class ImageEngine
{
    private readonly INtfsExtender _extender;
    private readonly IBootRepair _bootRepair;
    private readonly IOperationLog _log;

    public ImageEngine(INtfsExtender extender, IBootRepair bootRepair, IOperationLog log)
    {
        _extender = extender;
        _bootRepair = bootRepair;
        _log = log;
    }

    public OperationResult Save(
        DiskInfo source,
        string path,
        bool compress,
        ISourceVolumeAccessor volumes,
        IProgress<CopyProgress>? progress,
        CancellationToken cancellationToken)
    {
        if (source.Partitions.Any(partition => partition.ContainsWindows && !volumes.WasShadowed(ToPlanned(partition))))
            throw new OperationRejectedException("Keelson could not take a shadow copy of the running Windows volume, so the image was not created.");

        var metadata = new ImageMetadata
        {
            SectorSize = source.SectorSize,
            SourceDiskSize = source.SizeBytes,
            SourceModel = source.DisplayName,
            SourceSerial = source.Serial
        };

        var partial = true;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
            using (var stream = new FileStream(path, FileMode.Create, FileAccess.ReadWrite, FileShare.None))
            {
                var jobs = Describe(source, volumes, metadata, cancellationToken);
                using var builder = DiskImage.Create(stream, metadata, compress);
                var total = jobs.Aggregate(0UL, (sum, job) => sum + job.Bytes);
                ulong done = 0;
                var watch = System.Diagnostics.Stopwatch.StartNew();
                var buffer = new byte[1024 * 1024];
                foreach (var job in jobs)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    using var volume = volumes.Open(job.Partition);
                    foreach (var (offset, length) in job.Runs)
                    {
                        ulong cursor = 0;
                        while (cursor < length)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            var chunk = (int)Math.Min((ulong)buffer.Length, length - cursor);
                            volume.Read(offset + cursor, buffer.AsSpan(0, chunk));
                            builder.WriteChunk(job.Partition.SourceNumber, offset + cursor, buffer.AsSpan(0, chunk));
                            cursor += (ulong)chunk;
                            done += (ulong)chunk;
                            progress?.Report(new CopyProgress($"Saving {job.Partition.Name}", total == 0 ? 0 : done / (double)total * 0.8, done, total, Speed(done, watch), null));
                        }
                    }
                }

                builder.Complete();
            }

            progress?.Report(new CopyProgress("Verifying the image hash", 0.9, 0, 0, null, null));
            DiskImage.Inspect(path);
            partial = false;
            _log.Info($"Wrote image {path}.");
            return new OperationResult(true, false, $"Saved the image to {path}. The hash matches.", _log.FilePath, Array.Empty<string>());
        }
        catch (OperationCanceledException)
        {
            throw new CopyCancelledException("The image was cancelled and the partial file was removed. No disk was erased.", false, _log.FilePath, cancellationToken);
        }
        catch (ImageFormatException ex)
        {
            _log.Error("The image failed verification.", ex);
            throw new DiskIoException(
                $"The image was written but the verification hash did not match, so the file was removed. {ex.Message}",
                "Verifying the image hash",
                _log.FilePath,
                targetWasModified: false,
                ex);
        }
        catch (Exception ex) when (ex is not OperationRejectedException and not DiskIoException and not CopyCancelledException)
        {
            _log.Error("Could not save the image.", ex);
            throw new DiskIoException(
                $"The image could not be saved. {ex.Message} No disk was erased. The log is {_log.FilePath}.",
                "Saving the image",
                _log.FilePath,
                targetWasModified: false,
                ex);
        }
        finally
        {
            if (partial)
            {
                try { File.Delete(path); } catch { /* the error path already explains the failure */ }
            }
        }
    }

    public OperationResult Restore(
        string path,
        ClonePlan plan,
        BlockDevice target,
        string confirmation,
        IProgress<CopyProgress>? progress,
        CancellationToken cancellationToken)
    {
        if (!string.Equals(confirmation, OperationGuard.ErasePhrase, StringComparison.Ordinal))
            throw new OperationRejectedException("Type ERASE to confirm the target disk will be erased. Nothing was written.");
        if (plan.Target.IsSystemDisk)
            throw new OperationRejectedException("The target is the disk Windows is running from. Nothing was written.");

        progress?.Report(new CopyProgress("Verifying the image hash", 0.02, 0, 0, null, null));
        var inspection = DiskImage.Inspect(path);
        EnsureExtentsFit(plan, inspection);
        var warnings = new List<string>();
        var phase = "Verifying the image hash";
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            phase = "Writing the partition table";
            target.BeginCloneWrites(GptDiskFactory.FromPlan(plan), cancellationToken);
            phase = "Restoring partitions";
            RestorePayloads(path, plan, target, progress, cancellationToken);
            ApplyIdentity(plan, target, inspection, warnings);
            phase = "Bringing the target disk online";
        }
        catch (OperationRejectedException)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            throw new CopyCancelledException(
                target.DestructiveWritesStarted
                    ? "The restore was cancelled. The target disk is incomplete and is not safe to boot."
                    : "The restore was cancelled before the target disk was changed.",
                target.DestructiveWritesStarted,
                _log.FilePath,
                cancellationToken);
        }
        catch (Exception ex) when (ex is not DiskIoException)
        {
            _log.Error($"Restore failed during {phase}.", ex);
            var changed = target.DestructiveWritesStarted
                ? "The target disk is incomplete and is not safe to boot."
                : "Nothing on the target was changed.";
            throw new DiskIoException(
                $"The restore stopped during {phase}. {ex.Message} {changed} The log is {_log.FilePath}.",
                phase,
                _log.FilePath,
                target.DestructiveWritesStarted,
                ex);
        }
        finally
        {
            try { target.EndCloneWrites(); }
            catch (Exception ex) { _log.Error("Could not bring the target disk back online.", ex); }
        }

        if (plan.GrowsFlex && plan.FlexPartition is { } flex)
        {
            try
            {
                _extender.Extend(plan.Target.Number, flex.TargetOffset, flex.TargetLength, cancellationToken);
            }
            catch (Exception ex)
            {
                warnings.Add($"The image was restored, but {flex.Name} was not extended ({ex.Message}).");
            }
        }

        if (plan.WindowsPartition is { } windows && plan.EfiPartition is { } efi)
        {
            try
            {
                _bootRepair.RebuildUefi(plan.Target.Number, windows.TargetOffset, efi.TargetOffset, cancellationToken);
            }
            catch (Exception ex)
            {
                throw new DiskIoException(
                    $"The image was restored, but the boot files could not be rebuilt, so the target may not boot. {ex.Message}",
                    "Rebuilding boot files",
                    _log.FilePath,
                    targetWasModified: true,
                    ex);
            }
        }

        progress?.Report(new CopyProgress("Finished", 1, 0, 0, null, null));
        var summary = warnings.Count == 0
            ? $"Restored the image onto {plan.Target.DisplayName}."
            : $"Restored the image onto {plan.Target.DisplayName} with warnings.";
        _log.Info(summary);
        return new OperationResult(true, warnings.Count > 0, summary, _log.FilePath, warnings);
    }

    private static void EnsureExtentsFit(ClonePlan plan, ImageInspection inspection)
    {
        foreach (var extent in inspection.Extents)
        {
            var partition = plan.Partitions.FirstOrDefault(item => item.SourceNumber == extent.PartitionNumber);
            if (partition is null)
                throw new OperationRejectedException("The image contains a partition that is not in the restore plan. Nothing was written.");
            if (extent.Offset + extent.Length > partition.TargetLength)
                throw new OperationRejectedException($"{partition.Name} has data past the end of the smaller target. Nothing was written. Choose a larger disk, or shrink the volume in Disk Management before making a new image.");
        }

        if (plan.ShrinksFlex && plan.FlexPartition is { } flex
            && inspection.BootSectors.TryGetValue(flex.SourceNumber, out var bootBytes))
        {
            var boot = NtfsBootSector.Parse(bootBytes);
            if (boot.IsValid)
            {
                var clusters = flex.TargetLength / (ulong)boot.BytesPerCluster;
                if (boot.MftLcn >= clusters || boot.MftMirrorLcn >= clusters)
                    throw new OperationRejectedException("NTFS metadata in the image sits past the end of the smaller disk. Nothing was written.");
            }
        }
    }

    private void ApplyIdentity(ClonePlan plan, BlockDevice target, ImageInspection inspection, List<string> warnings)
    {
        foreach (var partition in plan.Partitions.Where(item => item.FileSystem == FileSystemKind.Ntfs))
        {
            if (!inspection.BootSectors.TryGetValue(partition.SourceNumber, out var bootBytes))
                continue;
            var boot = NtfsBootSector.Parse(bootBytes);
            if (!boot.IsValid)
                continue;
            var filesystem = Math.Min(boot.VolumeLengthBytes, partition.TargetLength);
            filesystem = filesystem / (ulong)boot.BytesPerCluster * (ulong)boot.BytesPerCluster;
            if (filesystem == 0)
                continue;
            NtfsPatcher.Apply(target, partition, boot, filesystem, null, 0, _log, warnings);
        }
    }

    private static void RestorePayloads(string path, ClonePlan plan, BlockDevice target, IProgress<CopyProgress>? progress, CancellationToken cancellationToken)
    {
        using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        _ = DiskImage.ReadMetadata(stream);
        var prefix = new byte[12];
        stream.Position = 12;
        DiskImage.ReadExact(stream, prefix);
        var flags = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(prefix);
        var headerLength = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(prefix.AsSpan(8));
        var deflate = (flags & DiskImage.FlagDeflate) != 0;
        stream.Position = headerLength;
        ulong done = 0;
        var indexBytes = new byte[4];
        var offsetBytes = new byte[8];
        var lengths = new byte[8];
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            DiskImage.ReadExact(stream, indexBytes);
            var index = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(indexBytes);
            if (index < 0)
                break;
            DiskImage.ReadExact(stream, offsetBytes);
            var offset = System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(offsetBytes);
            DiskImage.ReadExact(stream, lengths);
            var uncompressedLength = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(lengths);
            var storedLength = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(lengths.AsSpan(4));
            var stored = new byte[storedLength];
            DiskImage.ReadExact(stream, stored);
            var payload = deflate ? DiskImage.Inflate(stored, uncompressedLength) : stored;
            var partition = plan.Partitions.First(item => item.SourceNumber == index);
            target.Write(partition.TargetOffset + offset, payload);
            done += (ulong)payload.Length;
            progress?.Report(new CopyProgress($"Restoring {partition.Name}", 0.9, done, 0, null, null));
        }
    }

    private List<SaveJob> Describe(DiskInfo source, ISourceVolumeAccessor volumes, ImageMetadata metadata, CancellationToken cancellationToken)
    {
        var jobs = new List<SaveJob>();
        foreach (var partition in source.Partitions.OrderBy(item => item.OffsetBytes))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var planned = ToPlanned(partition);
            var record = new ImagePartitionRecord
            {
                Number = partition.Number,
                SourceOffset = partition.OffsetBytes,
                Length = partition.LengthBytes,
                Name = PartitionClassifier.DisplayName(partition),
                TypeId = (partition.TypeId == Guid.Empty ? GptTypes.BasicData : partition.TypeId).ToString(),
                Attributes = partition.Attributes,
                FileSystem = partition.FileSystem.ToString(),
                Role = (partition.Role == PartitionRole.Unknown ? PartitionClassifier.Classify(partition) : partition.Role).ToString(),
                ContainsWindows = partition.ContainsWindows,
                UsedClustersOnly = partition.FileSystem == FileSystemKind.Ntfs,
                DriveLetter = partition.DriveLetter,
                VolumeBytes = partition.VolumeBytes,
                FreeBytes = partition.FreeBytes,
                FilesystemBytes = partition.LengthBytes,
                HighestUsedExclusive = partition.LengthBytes
            };

            List<(ulong Offset, ulong Length)> runs;
            if (partition.FileSystem != FileSystemKind.Ntfs)
            {
                runs = new List<(ulong, ulong)> { (0, partition.LengthBytes) };
            }
            else
            {
                using var volume = volumes.Open(planned);
                var bootBytes = SectorIo.Read(volume, 0, 512);
                var boot = NtfsBootSector.Parse(bootBytes);
                if (!boot.IsValid)
                {
                    runs = new List<(ulong, ulong)> { (0, partition.LengthBytes) };
                    record.UsedClustersOnly = false;
                }
                else
                {
                    record.BootSectorBase64 = Convert.ToBase64String(boot.Bytes);
                    var filesystem = Math.Min(boot.VolumeLengthBytes, partition.LengthBytes);
                    record.FilesystemBytes = filesystem;
                    var bitmap = volumes.ReadBitmap(planned);
                    if (bitmap is null)
                    {
                        runs = new List<(ulong, ulong)> { (0, AlignDown(filesystem, boot.BytesPerSector)) };
                        record.UsedClustersOnly = false;
                        record.HighestUsedExclusive = filesystem;
                    }
                    else
                    {
                        var clusters = filesystem / (ulong)boot.BytesPerCluster;
                        record.HighestUsedExclusive = ClusterMap.AllocatedEnd(bitmap, boot.BytesPerCluster, clusters);
                        runs = ClusterMap.Merge(ClusterMap.UsedRuns(bitmap, boot.BytesPerCluster, clusters));
                        runs.Add((0, Math.Min(filesystem, 8192UL)));
                        var mft = boot.MftLcn * (ulong)boot.BytesPerCluster;
                        if (mft < filesystem)
                            runs.Add((mft, Math.Min(filesystem - mft, (ulong)boot.FileRecordSize * 16)));
                        runs = ClusterMap.Merge(runs);
                    }
                }
            }

            runs = runs.OrderBy(run => run.Offset).ToList();
            metadata.Partitions.Add(record);
            var bytes = runs.Aggregate(0UL, (sum, run) => sum + run.Length);
            jobs.Add(new SaveJob(planned, runs, bytes));
        }

        return jobs;
    }

    private static PlannedPartition ToPlanned(PartitionInfo partition) => new()
    {
        SourceNumber = partition.Number,
        Role = partition.Role,
        TypeId = partition.TypeId,
        Name = PartitionClassifier.DisplayName(partition),
        SourceOffset = partition.OffsetBytes,
        SourceLength = partition.LengthBytes,
        TargetOffset = partition.OffsetBytes,
        TargetLength = partition.LengthBytes,
        FileSystem = partition.FileSystem,
        ContainsWindows = partition.ContainsWindows,
        UsedClustersOnly = partition.FileSystem == FileSystemKind.Ntfs,
        VolumePath = partition.VolumePath,
        DriveLetter = partition.DriveLetter
    };

    private static ulong AlignDown(ulong value, int unit) => value / (ulong)unit * (ulong)unit;

    private static double? Speed(ulong done, System.Diagnostics.Stopwatch watch) =>
        watch.Elapsed.TotalSeconds < 0.5 || done == 0 ? null : done / watch.Elapsed.TotalSeconds;

    private sealed record SaveJob(PlannedPartition Partition, IReadOnlyList<(ulong Offset, ulong Length)> Runs, ulong Bytes);
}
