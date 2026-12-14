namespace Keelson.Tests;

public class ImageTests
{
    [Fact]
    public void Compressed_image_round_trips_and_a_flipped_byte_fails_verification()
    {
        var sourceInfo = Fixtures.LaptopSource();
        using var source = new MemoryBlockDevice(512, sourceInfo.SizeBytes);
        var windows = sourceInfo.Partitions.Single(partition => partition.ContainsWindows);
        var boot = NtfsBootSector.Create(512, 8, windows.LengthBytes / 512, 4, 2, 0x42);
        SectorIo.Write(source, windows.OffsetBytes, boot.Bytes);
        Fixtures.Fill(source, windows.OffsetBytes + 20UL * 4096, 4096, 0x5A);
        Fixtures.Fill(source, sourceInfo.Partitions[0].OffsetBytes, 64 * 1024, 0xE1);
        var volumes = new ScriptedVolumes { Disk = source };
        volumes.Shadowed.Add(windows.Number);
        volumes.Bitmaps[windows.Number] = Fixtures.Bitmap(5120, 0, 4, 20);

        var path = Path.Combine(Path.GetTempPath(), $"keelson-{Guid.NewGuid():N}.keelson");
        try
        {
            var saved = new ImageEngine(new RecordingExtender(), new RecordingBoot(), new MemoryLog())
                .Save(sourceInfo, path, compress: true, volumes, null, CancellationToken.None);
            Assert.True(saved.Success);
            var metadata = DiskImage.ReadMetadata(path);
            Assert.Equal("Keelson", metadata.Product);
            Assert.Contains(metadata.Partitions, partition => partition.ContainsWindows && partition.HighestUsedExclusive > 0);

            var targetInfo = Fixtures.TargetDisk(60);
            var imageSource = DiskImage.ToSourceDisk(metadata);
            var minimums = metadata.Partitions.ToDictionary(partition => partition.Number, partition => partition.HighestUsedExclusive);
            var plan = Assert.IsType<LayoutResult.Ok>(LayoutPlanner.Plan(imageSource, targetInfo, new SequenceIds(), minimums)).Plan;
            using var target = new MemoryBlockDevice(512, targetInfo.SizeBytes, 0xA5);
            var extender = new RecordingExtender();
            var bootRepair = new RecordingBoot();
            var restored = new ImageEngine(extender, bootRepair, new MemoryLog()).Restore(path, plan, target, "ERASE", null, CancellationToken.None);
            Assert.True(restored.Success, string.Join(" ", restored.Warnings));
            Assert.Equal(0x5A, target.Bytes[(int)(plan.WindowsPartition!.TargetOffset + 20UL * 4096)]);
            Assert.Equal(0xE1, target.Bytes[(int)plan.EfiPartition!.TargetOffset]);
            var targetBoot = NtfsBootSector.Parse(SectorIo.Read(target, plan.WindowsPartition.TargetOffset, 512));
            Assert.NotEqual(boot.VolumeSerial, targetBoot.VolumeSerial);
            Assert.NotEmpty(extender.Calls);
            Assert.NotEmpty(bootRepair.Calls);

            var bytes = File.ReadAllBytes(path);
            bytes[bytes.Length / 2] ^= 0xFF;
            File.WriteAllBytes(path, bytes);
            Assert.Throws<ImageFormatException>(() => DiskImage.Inspect(path));
        }
        finally
        {
            if (File.Exists(path))
                File.Delete(path);
        }
    }

    [Fact]
    public void Restore_to_a_too_small_disk_is_refused_before_writing()
    {
        var sourceInfo = Fixtures.LaptopSource();
        using var source = new MemoryBlockDevice(512, sourceInfo.SizeBytes);
        var windows = sourceInfo.Partitions.Single(partition => partition.ContainsWindows);
        SectorIo.Write(source, windows.OffsetBytes, NtfsBootSector.Create(512, 8, windows.LengthBytes / 512, 4, 2, 1).Bytes);
        Fixtures.Fill(source, windows.OffsetBytes + 4000UL * 4096, 4096, 0x11);
        var volumes = new ScriptedVolumes { Disk = source };
        volumes.Shadowed.Add(windows.Number);
        volumes.Bitmaps[windows.Number] = Fixtures.Bitmap(5120, 0, 4, 4000);
        var path = Path.Combine(Path.GetTempPath(), $"keelson-{Guid.NewGuid():N}.keelson");
        try
        {
            new ImageEngine(new RecordingExtender(), new RecordingBoot(), new MemoryLog())
                .Save(sourceInfo, path, false, volumes, null, CancellationToken.None);
            var metadata = DiskImage.ReadMetadata(path);
            var minimums = metadata.Partitions.ToDictionary(partition => partition.Number, partition => Math.Min(partition.HighestUsedExclusive, 8UL * Fixtures.Mb));
            var plan = Assert.IsType<LayoutResult.Ok>(LayoutPlanner.Plan(DiskImage.ToSourceDisk(metadata), Fixtures.TargetDisk(32), new SequenceIds(), minimums)).Plan;
            using var target = new MemoryBlockDevice(512, plan.Target.SizeBytes, 0xA5);
            var error = Assert.Throws<OperationRejectedException>(() =>
                new ImageEngine(new RecordingExtender(), new RecordingBoot(), new MemoryLog()).Restore(path, plan, target, "ERASE", null, CancellationToken.None));
            Assert.Contains("Nothing was written", error.Message);
            Assert.All(target.Bytes, value => Assert.Equal(0xA5, value));
        }
        finally
        {
            if (File.Exists(path))
                File.Delete(path);
        }
    }
}
