namespace Keelson;

public sealed class NtfsBootSector
{
    public NtfsBootSector(byte[] bytes)
    {
        if (bytes.Length < 512)
            throw new ArgumentException("An NTFS boot sector needs 512 bytes.", nameof(bytes));
        Bytes = bytes.Length == 512 ? bytes : bytes.AsSpan(0, 512).ToArray();
    }

    public byte[] Bytes { get; }

    public bool IsValid =>
        Bytes.AsSpan(3, 8).SequenceEqual("NTFS    "u8)
        && BytesPerSector is 512 or 4096
        && SectorsPerCluster > 0
        && (SectorsPerCluster & (SectorsPerCluster - 1)) == 0
        && TotalSectors > 0
        && Bytes[0x1FE] == 0x55
        && Bytes[0x1FF] == 0xAA;

    public ushort BytesPerSector => System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(Bytes.AsSpan(0x0B));
    public byte SectorsPerCluster => Bytes[0x0D];
    public int BytesPerCluster => BytesPerSector * SectorsPerCluster;
    public ulong TotalSectors => System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(Bytes.AsSpan(0x28));
    public ulong VolumeLengthBytes => TotalSectors * BytesPerSector;
    public ulong MftLcn => System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(Bytes.AsSpan(0x30));
    public ulong MftMirrorLcn => System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(Bytes.AsSpan(0x38));
    public ulong VolumeSerial => System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(Bytes.AsSpan(0x48));
    public int FileRecordSize => RecordSize(Bytes[0x40], BytesPerCluster);

    public static NtfsBootSector Parse(ReadOnlySpan<byte> sector) => new(sector.ToArray());

    public NtfsBootSector WithVolumeSerial(ulong serial) => Rewrite(bytes =>
        System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(0x48), serial));

    public NtfsBootSector WithTotalSectors(ulong totalSectors) => Rewrite(bytes =>
        System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(0x28), totalSectors));

    public static NtfsBootSector Create(
        ushort bytesPerSector,
        byte sectorsPerCluster,
        ulong totalSectors,
        ulong mftLcn,
        ulong mftMirrorLcn,
        ulong volumeSerial,
        sbyte clustersPerFileRecord = -10,
        sbyte clustersPerIndex = -10)
    {
        var bytes = new byte[512];
        bytes[0] = 0xEB;
        bytes[1] = 0x52;
        bytes[2] = 0x90;
        "NTFS    "u8.CopyTo(bytes.AsSpan(3));
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(0x0B), bytesPerSector);
        bytes[0x0D] = sectorsPerCluster;
        bytes[0x15] = 0xF8;
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(0x18), 63);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(0x1A), 255);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(0x28), totalSectors);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(0x30), mftLcn);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(0x38), mftMirrorLcn);
        bytes[0x40] = unchecked((byte)clustersPerFileRecord);
        bytes[0x44] = unchecked((byte)clustersPerIndex);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(0x48), volumeSerial);
        bytes[0x1FE] = 0x55;
        bytes[0x1FF] = 0xAA;
        StampChecksum(bytes);
        return new NtfsBootSector(bytes);
    }

    public static int RecordSize(byte clustersPerRecord, int bytesPerCluster)
    {
        var signed = unchecked((sbyte)clustersPerRecord);
        return signed < 0 ? 1 << -signed : signed * bytesPerCluster;
    }

    /// <summary>Sum of the little-endian 32-bit words in the boot sector, skipping the checksum field at offset 0x50.</summary>
    public static uint Checksum(ReadOnlySpan<byte> sector)
    {
        uint sum = 0;
        for (var offset = 0; offset < 512; offset += 4)
        {
            if (offset == 0x50)
                continue;
            sum += System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(sector.Slice(offset, 4));
        }

        return sum;
    }

    private NtfsBootSector Rewrite(Action<byte[]> edit)
    {
        var copy = Bytes.ToArray();
        edit(copy);
        StampChecksum(copy);
        return new NtfsBootSector(copy);
    }

    private static void StampChecksum(byte[] bytes)
    {
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(0x50), 0);
        var sum = Checksum(bytes);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(0x50), sum);
    }
}

public sealed class NtfsFileRecord
{
    private NtfsFileRecord(byte[] logical) => Logical = logical;

    public byte[] Logical { get; }

    public static bool TryParse(ReadOnlySpan<byte> onDisk, out NtfsFileRecord record, out string error)
    {
        record = null!;
        if (onDisk.Length < 512 || onDisk.Length % 512 != 0)
        {
            error = "The file record length is not a multiple of 512 bytes.";
            return false;
        }

        if (!onDisk.StartsWith("FILE"u8))
        {
            error = "The file record does not start with the NTFS FILE signature.";
            return false;
        }

        var usaOffset = System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(onDisk.Slice(4));
        var usaCount = System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(onDisk.Slice(6));
        if (usaCount != 1 + onDisk.Length / 512 || usaOffset + usaCount * 2 > onDisk.Length)
        {
            error = "The file record update sequence is the wrong size.";
            return false;
        }

        var logical = onDisk.ToArray();
        var sequence = System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(logical.AsSpan(usaOffset));
        for (var sector = 1; sector < usaCount; sector++)
        {
            var end = sector * 512 - 2;
            var marker = System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(logical.AsSpan(end));
            if (marker != sequence)
            {
                error = "The file record update sequence does not match the sector.";
                return false;
            }

            var original = System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(logical.AsSpan(usaOffset + sector * 2));
            System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(logical.AsSpan(end), original);
        }

        record = new NtfsFileRecord(logical);
        error = "";
        return true;
    }

    public byte[] ToOnDisk()
    {
        var onDisk = (byte[])Logical.Clone();
        var usaOffset = System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(onDisk.AsSpan(4));
        var usaCount = System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(onDisk.AsSpan(6));
        var sequence = System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(onDisk.AsSpan(usaOffset));
        sequence++;
        if (sequence == 0)
            sequence = 1;
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(onDisk.AsSpan(usaOffset), sequence);
        for (var sector = 1; sector < usaCount; sector++)
        {
            var end = sector * 512 - 2;
            var original = System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(onDisk.AsSpan(end));
            System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(onDisk.AsSpan(usaOffset + sector * 2), original);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(onDisk.AsSpan(end), sequence);
        }

        return onDisk;
    }

    public bool TryReadResident(uint attributeType, Span<byte> destination)
    {
        if (!TryFindAttribute(attributeType, out var offset, out _, out var nonResident) || nonResident)
            return false;
        var valueLength = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(Logical.AsSpan(offset + 0x10));
        var valueOffset = System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(Logical.AsSpan(offset + 0x14));
        if (valueLength != (uint)destination.Length || offset + valueOffset + destination.Length > Logical.Length)
            return false;
        Logical.AsSpan(offset + valueOffset, destination.Length).CopyTo(destination);
        return true;
    }

    public bool TryReplaceResident(uint attributeType, ReadOnlySpan<byte> value)
    {
        if (!TryFindAttribute(attributeType, out var offset, out var length, out var nonResident))
            return false;
        if (nonResident)
            return false;
        var valueLength = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(Logical.AsSpan(offset + 0x10));
        var valueOffset = System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(Logical.AsSpan(offset + 0x14));
        if (valueLength != (uint)value.Length || offset + valueOffset + value.Length > Logical.Length)
            return false;
        value.CopyTo(Logical.AsSpan(offset + valueOffset, value.Length));
        return true;
    }

    public bool TryReadDataRuns(out IReadOnlyList<(long Lcn, ulong Clusters)> runs, out string error)
    {
        runs = Array.Empty<(long, ulong)>();
        if (!TryFindAttribute(0x80, out var offset, out _, out var nonResident) || !nonResident)
        {
            error = "The file record has no non-resident $DATA attribute.";
            return false;
        }

        var startVcn = System.Buffers.Binary.BinaryPrimitives.ReadInt64LittleEndian(Logical.AsSpan(offset + 0x10));
        if (startVcn != 0)
        {
            error = "The $DATA attribute does not start at the first cluster.";
            return false;
        }

        var runOffset = System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(Logical.AsSpan(offset + 0x20));
        if (!TryDecodeRuns(Logical.AsSpan(offset + runOffset), out var decoded, out error))
            return false;
        runs = decoded;
        return true;
    }

    public bool TryShrinkSingleDataRun(ulong newDataBytes, int bytesPerCluster, ulong volumeClusters, out string error)
    {
        if (bytesPerCluster <= 0)
        {
            error = "The cluster size is invalid.";
            return false;
        }

        if (!TryFindAttribute(0x80, out var offset, out _, out var nonResident) || !nonResident)
        {
            error = "The $Bitmap file record is not in the simple form Keelson can shrink.";
            return false;
        }

        var flags = System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(Logical.AsSpan(offset + 0x0C));
        if (flags != 0)
        {
            error = "The $Bitmap attribute is compressed, encrypted, or sparse. Keelson will not rewrite it.";
            return false;
        }

        var runOffset = System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(Logical.AsSpan(offset + 0x20));
        var runSpan = Logical.AsSpan(offset + runOffset);
        if (runSpan.IsEmpty || runSpan[0] == 0)
        {
            error = "The $Bitmap attribute has no cluster run.";
            return false;
        }

        var header = runSpan[0];
        var lengthBytes = header & 0x0F;
        var offsetBytes = (header >> 4) & 0x0F;
        if (lengthBytes is < 1 or > 8 || offsetBytes is < 1 or > 8)
        {
            error = "The $Bitmap cluster run uses an encoding Keelson does not rewrite.";
            return false;
        }

        if (1 + lengthBytes + offsetBytes >= runSpan.Length || runSpan[1 + lengthBytes + offsetBytes] != 0)
        {
            error = "The $Bitmap file is stored in more than one piece. Shrink it in Disk Management first.";
            return false;
        }

        if (!TryDecodeRuns(runSpan, out var runs, out error) || runs.Count != 1 || runs[0].Lcn < 0)
        {
            error = string.IsNullOrEmpty(error) ? "The $Bitmap cluster run could not be read." : error;
            return false;
        }

        var clustersNeeded = (newDataBytes + (ulong)bytesPerCluster - 1) / (ulong)bytesPerCluster;
        if (clustersNeeded == 0 || clustersNeeded > runs[0].Clusters)
        {
            error = "Shrinking would need a larger $Bitmap than the volume has.";
            return false;
        }

        if ((ulong)runs[0].Lcn + clustersNeeded > volumeClusters)
        {
            error = "The NTFS allocation bitmap itself sits past the end of the smaller disk.";
            return false;
        }

        if (!Fits(clustersNeeded, lengthBytes))
        {
            error = "The shrunk $Bitmap length does not fit the existing record.";
            return false;
        }

        WriteLittle(Logical.AsSpan(offset + runOffset + 1, lengthBytes), clustersNeeded);
        var allocated = clustersNeeded * (ulong)bytesPerCluster;
        System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(Logical.AsSpan(offset + 0x18), clustersNeeded - 1);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(Logical.AsSpan(offset + 0x28), allocated);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(Logical.AsSpan(offset + 0x30), newDataBytes);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(Logical.AsSpan(offset + 0x38), newDataBytes);
        error = "";
        return true;
    }

    private bool TryFindAttribute(uint type, out int offset, out int length, out bool nonResident)
    {
        offset = System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(Logical.AsSpan(0x14));
        while (offset + 8 <= Logical.Length)
        {
            var attributeType = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(Logical.AsSpan(offset));
            if (attributeType == 0xFFFF_FFFF)
                break;
            length = (int)System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(Logical.AsSpan(offset + 4));
            if (length < 8 || offset + length > Logical.Length)
                break;
            if (attributeType == type && Logical[offset + 9] == 0)
            {
                nonResident = Logical[offset + 8] != 0;
                return true;
            }

            offset += length;
        }

        length = 0;
        nonResident = false;
        return false;
    }

    private static bool TryDecodeRuns(ReadOnlySpan<byte> runs, out List<(long Lcn, ulong Clusters)> decoded, out string error)
    {
        decoded = new List<(long, ulong)>();
        long lcn = 0;
        var index = 0;
        while (index < runs.Length && runs[index] != 0)
        {
            var header = runs[index++];
            var lengthBytes = header & 0x0F;
            var offsetBytes = (header >> 4) & 0x0F;
            if (lengthBytes is < 1 or > 8 || offsetBytes > 8 || index + lengthBytes + offsetBytes > runs.Length)
            {
                error = "A cluster run in the file record is truncated.";
                return false;
            }

            ulong clusters = 0;
            for (var byteIndex = 0; byteIndex < lengthBytes; byteIndex++)
                clusters |= (ulong)runs[index++] << (8 * byteIndex);

            if (offsetBytes == 0)
            {
                decoded.Add((-1, clusters));
                continue;
            }

            long delta = 0;
            for (var byteIndex = 0; byteIndex < offsetBytes; byteIndex++)
                delta |= (long)runs[index++] << (8 * byteIndex);
            var shift = 64 - offsetBytes * 8;
            delta = (delta << shift) >> shift;
            lcn += delta;
            decoded.Add((lcn, clusters));
        }

        error = "";
        return decoded.Count > 0;
    }

    private static bool Fits(ulong value, int bytes)
    {
        if (bytes >= 8)
            return true;
        var limit = 1UL << (bytes * 8);
        return value < limit;
    }

    private static void WriteLittle(Span<byte> destination, ulong value)
    {
        for (var index = 0; index < destination.Length; index++)
        {
            destination[index] = (byte)(value & 0xFF);
            value >>= 8;
        }
    }
}

public sealed record ShrinkVerdict(bool IsSafe, string Reason, ulong FilesystemBytes, byte[]? PatchedBitmapRecord, ulong BitmapRecordOffset);

public static class NtfsShrink
{
    public static ShrinkVerdict Check(NtfsBootSector boot, ReadOnlySpan<byte> allocationBitmap, ulong newFilesystemBytes, ReadOnlySpan<byte> mftHead)
    {
        if (!boot.IsValid)
            return Unsafe("The partition does not start with a readable NTFS boot sector.");
        if (boot.BytesPerCluster <= 0 || newFilesystemBytes % (ulong)boot.BytesPerCluster != 0)
            return Unsafe("The smaller size is not a whole number of NTFS clusters.");
        if (newFilesystemBytes > boot.VolumeLengthBytes)
            return Unsafe("The shrink size is larger than the NTFS volume.");

        var newClusters = newFilesystemBytes / (ulong)boot.BytesPerCluster;
        var recordSize = boot.FileRecordSize;
        if (recordSize < 512 || recordSize > mftHead.Length)
            return Unsafe("Keelson could not read the NTFS file records needed to shrink this volume.");

        if (boot.MftLcn >= newClusters || boot.MftMirrorLcn >= newClusters)
            return Unsafe("NTFS keeps a metadata copy past the end of the smaller disk. Shrink the volume in Windows Disk Management (that moves the metadata), then clone again. Nothing was written.");

        var mirrorBytes = (ulong)Math.Max(recordSize * 4, boot.BytesPerCluster);
        var mirrorClusters = (mirrorBytes + (ulong)boot.BytesPerCluster - 1) / (ulong)boot.BytesPerCluster;
        if (boot.MftMirrorLcn + mirrorClusters > newClusters)
            return Unsafe("The NTFS mirror metadata would fall off the end of the smaller disk. Shrink the volume in Disk Management first. Nothing was written.");

        var oldClusters = boot.VolumeLengthBytes / (ulong)boot.BytesPerCluster;
        for (ulong cluster = newClusters; cluster < oldClusters; cluster++)
        {
            if (ClusterMap.IsAllocated(allocationBitmap, cluster))
                return Unsafe("Files are stored near the end of the volume, so the copy would not fit. Shrink the partition in Windows Disk Management, which moves those files, and try again. Nothing was written.");
        }

        // mftHead starts at the first byte of $MFT (record 0), not at the start of the volume.
        if (!NtfsFileRecord.TryParse(mftHead[..recordSize], out var mft, out var error))
            return Unsafe($"Keelson could not read the $MFT record, so it will not shrink this volume ({error}). Nothing was written.");
        if (!mft.TryReadDataRuns(out var mftRuns, out error))
            return Unsafe($"Keelson could not read where $MFT is stored ({error}). Nothing was written.");
        foreach (var (lcn, clusters) in mftRuns)
        {
            if (lcn < 0 || (ulong)lcn + clusters > newClusters)
                return Unsafe("The Master File Table extends past the end of the smaller disk. Shrink the volume in Disk Management first. Nothing was written.");
        }

        var bitmapIndex = 6;
        var bitmapOffset = bitmapIndex * recordSize;
        if (bitmapOffset + recordSize > mftHead.Length)
            return Unsafe("The $Bitmap file record is outside the portion of the MFT Keelson read. Nothing was written.");
        if (!NtfsFileRecord.TryParse(mftHead.Slice(bitmapOffset, recordSize), out var bitmapRecord, out error))
            return Unsafe($"Keelson could not read the NTFS allocation bitmap record ({error}). Nothing was written.");

        var newBitmapBytes = (newClusters + 7) / 8;
        if (!bitmapRecord.TryShrinkSingleDataRun(newBitmapBytes, boot.BytesPerCluster, newClusters, out error))
            return Unsafe($"{error} Nothing was written.");

        return new ShrinkVerdict(true, "", newFilesystemBytes, bitmapRecord.ToOnDisk(), (ulong)bitmapOffset);
    }

    private static ShrinkVerdict Unsafe(string reason) => new(false, reason, 0, null, 0);
}

public static class ClusterMap
{
    public static bool IsAllocated(ReadOnlySpan<byte> bitmap, ulong cluster)
    {
        var index = cluster / 8;
        if (index >= (ulong)bitmap.Length)
            return true;
        var bit = (int)(cluster % 8);
        return (bitmap[(int)index] & (1 << bit)) != 0;
    }

    public static ulong AllocatedEnd(ReadOnlySpan<byte> bitmap, int clusterSize, ulong clusterCount)
    {
        if (clusterSize <= 0)
            return 0;
        var limit = Math.Min(clusterCount, (ulong)bitmap.Length * 8);
        for (var cluster = limit; cluster > 0; cluster--)
        {
            if (IsAllocated(bitmap, cluster - 1))
                return cluster * (ulong)clusterSize;
        }

        return 0;
    }

    public static List<(ulong Offset, ulong Length)> UsedRuns(ReadOnlySpan<byte> bitmap, int clusterSize, ulong maxClusters)
    {
        var runs = new List<(ulong Offset, ulong Length)>();
        ulong cluster = 0;
        var limit = Math.Min(maxClusters, (ulong)bitmap.Length * 8);
        while (cluster < limit)
        {
            while (cluster < limit && !IsAllocated(bitmap, cluster))
                cluster++;
            if (cluster >= limit)
                break;
            var start = cluster;
            while (cluster < limit && IsAllocated(bitmap, cluster))
                cluster++;
            runs.Add((start * (ulong)clusterSize, (cluster - start) * (ulong)clusterSize));
        }

        // Clusters the bitmap does not cover are treated as allocated so a short bitmap cannot drop data.
        if (maxClusters > (ulong)bitmap.Length * 8)
        {
            var start = (ulong)bitmap.Length * 8;
            runs.Add((start * (ulong)clusterSize, (maxClusters - start) * (ulong)clusterSize));
        }

        return runs;
    }

    public static List<(ulong Offset, ulong Length)> Merge(List<(ulong Offset, ulong Length)> runs)
    {
        if (runs.Count == 0)
            return runs;
        runs.Sort((left, right) => left.Offset.CompareTo(right.Offset));
        var merged = new List<(ulong Offset, ulong Length)>();
        var current = runs[0];
        for (var index = 1; index < runs.Count; index++)
        {
            var next = runs[index];
            if (next.Offset <= current.Offset + current.Length)
            {
                var end = Math.Max(current.Offset + current.Length, next.Offset + next.Length);
                current = (current.Offset, end - current.Offset);
            }
            else
            {
                merged.Add(current);
                current = next;
            }
        }

        merged.Add(current);
        return merged;
    }
}

public static class NtfsIdentity
{
    public const uint ObjectIdAttribute = 0x40;

    public static ulong NewSerial()
    {
        Span<byte> bytes = stackalloc byte[8];
        System.Security.Cryptography.RandomNumberGenerator.Fill(bytes);
        var serial = System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(bytes);
        return serial == 0 ? 1 : serial;
    }

    public static byte[] NewObjectId()
    {
        var bytes = new byte[16];
        Guid.NewGuid().TryWriteBytes(bytes);
        return bytes;
    }
}
