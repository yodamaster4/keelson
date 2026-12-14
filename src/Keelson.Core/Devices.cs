namespace Keelson;

public interface ISourceVolumeAccessor : IDisposable
{
    /// <summary>A read-only view whose offset 0 is the first byte of the partition.</summary>
    BlockDevice Open(PlannedPartition partition);

    /// <summary>NTFS allocation bitmap (bit 1 = allocated, least-significant bit first). Null if this partition is not NTFS.</summary>
    byte[]? ReadBitmap(PlannedPartition partition);

    bool WasShadowed(PlannedPartition partition);
}

public interface INtfsExtender
{
    /// <summary>Grow an NTFS filesystem to <paramref name="newLengthBytes"/> after the partition has been enlarged.</summary>
    void Extend(int diskNumber, ulong partitionOffset, ulong newLengthBytes, CancellationToken cancellationToken);
}

public interface IBootRepair
{
    void RebuildUefi(int diskNumber, ulong windowsOffset, ulong efiOffset, CancellationToken cancellationToken);
}

/// <summary>
/// Sector-aligned block storage. Offsets and buffer lengths passed to <see cref="Read"/> and <see cref="Write"/>
/// must be multiples of <see cref="SectorSize"/>.
/// </summary>
public abstract class BlockDevice : IDisposable
{
    public abstract int SectorSize { get; }
    public abstract ulong Length { get; }
    public bool DestructiveWritesStarted { get; protected set; }

    public abstract void Read(ulong offset, Span<byte> destination);
    public abstract void Write(ulong offset, ReadOnlySpan<byte> source);

    public virtual void BeginCloneWrites(GptDisk gpt, CancellationToken cancellationToken)
    {
        GptCodec.Validate(this, gpt);
        cancellationToken.ThrowIfCancellationRequested();
        DestructiveWritesStarted = true;
        GptCodec.Write(this, gpt);
    }

    public virtual void EndCloneWrites()
    {
    }

    public abstract void Dispose();

    protected void RequireAligned(ulong offset, int length)
    {
        if (SectorSize <= 0 || (offset % (ulong)SectorSize) != 0 || length < 0 || (length % SectorSize) != 0)
            throw new ArgumentException($"Disk access at {offset} for {length} bytes is not aligned to the {SectorSize}-byte sector size.");
        if (offset + (ulong)length > Length)
            throw new IOException($"Read or write past the end of the disk at offset {offset}. The disk may have been disconnected.");
    }
}

public class MemoryBlockDevice : BlockDevice
{
    private readonly byte[] _data;

    public MemoryBlockDevice(int sectorSize, ulong length, byte fill = 0)
    {
        if (sectorSize is not (512 or 4096))
            throw new ArgumentOutOfRangeException(nameof(sectorSize));
        if (length % (ulong)sectorSize != 0)
            throw new ArgumentException("Length must be a whole number of sectors.", nameof(length));
        if (length > int.MaxValue)
            throw new ArgumentException("In-memory disks are limited to 2 GiB.", nameof(length));
        SectorSize = sectorSize;
        _data = new byte[(int)length];
        if (fill != 0)
            Array.Fill(_data, fill);
    }

    public override int SectorSize { get; }
    public override ulong Length => (ulong)_data.Length;

    public byte[] Bytes => _data;

    public override void Read(ulong offset, Span<byte> destination)
    {
        RequireAligned(offset, destination.Length);
        _data.AsSpan((int)offset, destination.Length).CopyTo(destination);
    }

    public override void Write(ulong offset, ReadOnlySpan<byte> source)
    {
        RequireAligned(offset, source.Length);
        source.CopyTo(_data.AsSpan((int)offset));
    }

    public override void Dispose()
    {
    }
}

public sealed class WindowDevice : BlockDevice
{
    private readonly BlockDevice _inner;
    private readonly ulong _base;
    private readonly bool _ownsInner;

    public WindowDevice(BlockDevice inner, ulong offset, ulong length, bool ownsInner = false)
    {
        if (offset % (ulong)inner.SectorSize != 0 || length % (ulong)inner.SectorSize != 0)
            throw new ArgumentException("A partition window must be sector aligned.");
        if (offset + length > inner.Length)
            throw new ArgumentException("The partition window extends past the disk.");
        _inner = inner;
        _base = offset;
        Length = length;
        _ownsInner = ownsInner;
    }

    public override int SectorSize => _inner.SectorSize;
    public override ulong Length { get; }

    public override void Read(ulong offset, Span<byte> destination)
    {
        RequireAligned(offset, destination.Length);
        _inner.Read(_base + offset, destination);
    }

    public override void Write(ulong offset, ReadOnlySpan<byte> source) =>
        throw new IOException("This partition view is read-only.");

    public override void Dispose()
    {
        if (_ownsInner)
            _inner.Dispose();
    }
}

public static class SectorIo
{
    public static byte[] Read(BlockDevice device, ulong offset, int count)
    {
        if (count < 0)
            throw new ArgumentOutOfRangeException(nameof(count));
        var sector = (ulong)device.SectorSize;
        var start = offset / sector * sector;
        var end = AlignUp(offset + (ulong)count, sector);
        var buffer = new byte[(int)(end - start)];
        device.Read(start, buffer);
        var slice = new byte[count];
        Buffer.BlockCopy(buffer, (int)(offset - start), slice, 0, count);
        return slice;
    }

    public static void Write(BlockDevice device, ulong offset, ReadOnlySpan<byte> data)
    {
        var sector = (ulong)device.SectorSize;
        var start = offset / sector * sector;
        var end = AlignUp(offset + (ulong)data.Length, sector);
        var buffer = new byte[(int)(end - start)];
        if (start != offset || (ulong)data.Length != (ulong)buffer.Length)
            device.Read(start, buffer);
        data.CopyTo(buffer.AsSpan((int)(offset - start)));
        device.Write(start, buffer);
    }

    public static ulong AlignUp(ulong value, ulong unit)
    {
        if (unit == 0)
            throw new ArgumentOutOfRangeException(nameof(unit));
        var remainder = value % unit;
        return remainder == 0 ? value : value + (unit - remainder);
    }

    public static ulong AlignDown(ulong value, ulong unit) => value / unit * unit;
}
