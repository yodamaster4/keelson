namespace Keelson.Tests;

public class EngineTests
{
    [Fact]
    public void Clone_copies_used_clusters_assigns_new_ids_and_rebuilds_boot()
    {
        var sourceInfo = Fixtures.LaptopSource();
        using var source = new MemoryBlockDevice(512, sourceInfo.SizeBytes);
        var windows = sourceInfo.Partitions.Single(partition => partition.ContainsWindows);
        var boot = NtfsBootSector.Create(512, 8, windows.LengthBytes / 512, mftLcn: 4, mftMirrorLcn: 2, volumeSerial: 0x1111);
        SectorIo.Write(source, windows.OffsetBytes, boot.Bytes);
        var originalId = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee");
        var record = Fixtures.ObjectRecord(originalId);
        SectorIo.Write(source, windows.OffsetBytes + 4UL * 4096 + 3UL * 1024, record);
        Fixtures.Fill(source, windows.OffsetBytes + 20UL * 4096, 4096, 0x5A);
        Fixtures.Fill(source, sourceInfo.Partitions[0].OffsetBytes, sourceInfo.Partitions[0].LengthBytes, 0xE1);
        Fixtures.Fill(source, sourceInfo.Partitions[3].OffsetBytes, 4096, 0x22);

        var plan = Assert.IsType<LayoutResult.Ok>(LayoutPlanner.Plan(sourceInfo, Fixtures.TargetDisk(60), new SequenceIds())).Plan;
        using var target = new MemoryBlockDevice(512, plan.Target.SizeBytes, 0xA5);
        var volumes = new ScriptedVolumes { Disk = source };
        volumes.Shadowed.Add(windows.Number);
        volumes.Bitmaps[windows.Number] = Fixtures.Bitmap(5120, 0, 1, 2, 3, 4, 5, 6, 7, 8, 20);
        var extender = new RecordingExtender();
        var bootRepair = new RecordingBoot();
        var result = new CloneEngine(extender, bootRepair, new MemoryLog()).Execute(plan, target, volumes, "ERASE", null, CancellationToken.None);

        Assert.True(result.Success);
        var gpt = GptCodec.Read(target);
        Assert.Equal(plan.TargetDiskId, gpt.DiskId);
        Assert.Equal(plan.TargetMbrSignature, gpt.MbrSignature);
        Assert.DoesNotContain(gpt.Partitions, partition => partition.UniqueId == windows.UniqueId);
        Assert.Equal(0xE1, target.Bytes[(int)plan.EfiPartition!.TargetOffset]);
        Assert.Equal(0xE1, target.Bytes[(int)(plan.EfiPartition.TargetOffset + plan.EfiPartition.TargetLength - 1)]);
        var copied = plan.WindowsPartition!.TargetOffset + 20UL * 4096;
        Assert.Equal(0x5A, target.Bytes[(int)copied]);
        Assert.Equal(0xA5, target.Bytes[(int)(plan.WindowsPartition.TargetOffset + 30UL * 4096)]);
        var targetBoot = NtfsBootSector.Parse(SectorIo.Read(target, plan.WindowsPartition.TargetOffset, 512));
        Assert.NotEqual(0x1111UL, targetBoot.VolumeSerial);
        Assert.Equal(boot.TotalSectors, targetBoot.TotalSectors);
        Assert.True(NtfsFileRecord.TryParse(SectorIo.Read(target, plan.WindowsPartition.TargetOffset + 4UL * 4096 + 3 * 1024, 1024), out var parsed, out var error), error);
        var id = new byte[16];
        Assert.True(parsed.TryReadResident(NtfsIdentity.ObjectIdAttribute, id));
        Assert.NotEqual(originalId, new Guid(id));
        Assert.Equal(0x22, target.Bytes[(int)plan.Partitions.Single(partition => partition.Role == PartitionRole.Recovery).TargetOffset]);
        Assert.Equal(0xE1, source.Bytes[(int)sourceInfo.Partitions[0].OffsetBytes]);
        var extend = Assert.Single(extender.Calls);
        Assert.Equal(plan.FlexPartition!.TargetLength, extend.Length);
        Assert.Single(bootRepair.Calls);
    }

    [Fact]
    public void Unsafe_shrink_does_not_write_the_target()
    {
        var sourceInfo = Fixtures.LaptopSource();
        using var source = new MemoryBlockDevice(512, sourceInfo.SizeBytes);
        var windows = sourceInfo.Partitions.Single(partition => partition.ContainsWindows);
        SectorIo.Write(source, windows.OffsetBytes, NtfsBootSector.Create(512, 8, windows.LengthBytes / 512, 4, 2, 1).Bytes);
        var plan = Assert.IsType<LayoutResult.Ok>(LayoutPlanner.Plan(
            sourceInfo,
            Fixtures.TargetDisk(32),
            new SequenceIds(),
            new Dictionary<int, ulong> { [3] = 8UL * Fixtures.Mb })).Plan;
        Assert.True(plan.ShrinksFlex);
        using var target = new MemoryBlockDevice(512, plan.Target.SizeBytes, 0xA5);
        var volumes = new ScriptedVolumes { Disk = source };
        volumes.Shadowed.Add(windows.Number);
        volumes.Bitmaps[windows.Number] = Fixtures.Bitmap(5120, 0, 4, 4000);
        var error = Assert.Throws<OperationRejectedException>(() =>
            new CloneEngine(new RecordingExtender(), new RecordingBoot(), new MemoryLog()).Execute(plan, target, volumes, "ERASE", null, CancellationToken.None));
        Assert.Contains("Nothing was written", error.Message);
        Assert.All(target.Bytes, value => Assert.Equal(0xA5, value));
    }

    [Fact]
    public void Safe_shrink_patches_the_boot_sector_and_does_not_extend()
    {
        var sourceInfo = Fixtures.LaptopSource();
        using var source = new MemoryBlockDevice(512, sourceInfo.SizeBytes);
        var windows = sourceInfo.Partitions.Single(partition => partition.ContainsWindows);
        var boot = NtfsBootSector.Create(512, 8, windows.LengthBytes / 512, 4, 2, 0x55);
        SectorIo.Write(source, windows.OffsetBytes, boot.Bytes);
        var head = new byte[boot.FileRecordSize * 8];
        Fixtures.DataRecord(4, 2, 4096, 8192).CopyTo(head, 0);
        Fixtures.DataRecord(6, 1, 4096, 640).CopyTo(head, 6 * boot.FileRecordSize);
        SectorIo.Write(source, windows.OffsetBytes + 4UL * 4096, head);
        Fixtures.Fill(source, windows.OffsetBytes + 20UL * 4096, 4096, 0x3C);

        var plan = Assert.IsType<LayoutResult.Ok>(LayoutPlanner.Plan(
            sourceInfo,
            Fixtures.TargetDisk(32),
            new SequenceIds(),
            new Dictionary<int, ulong> { [3] = 8UL * Fixtures.Mb })).Plan;
        using var target = new MemoryBlockDevice(512, plan.Target.SizeBytes, 0xA5);
        var volumes = new ScriptedVolumes { Disk = source };
        volumes.Shadowed.Add(windows.Number);
        volumes.Bitmaps[windows.Number] = Fixtures.Bitmap(5120, 0, 1, 2, 4, 5, 6, 20);
        var extender = new RecordingExtender();
        var result = new CloneEngine(extender, new RecordingBoot(), new MemoryLog()).Execute(plan, target, volumes, "ERASE", null, CancellationToken.None);

        Assert.True(result.Success, string.Join(" ", result.Warnings));
        var patched = NtfsBootSector.Parse(SectorIo.Read(target, plan.WindowsPartition!.TargetOffset, 512));
        Assert.True(patched.VolumeLengthBytes < boot.VolumeLengthBytes);
        Assert.True(patched.VolumeLengthBytes <= plan.WindowsPartition.TargetLength);
        Assert.Equal(0x3C, target.Bytes[(int)(plan.WindowsPartition.TargetOffset + 20UL * 4096)]);
        Assert.Empty(extender.Calls);
    }

    [Fact]
    public void Missing_confirmation_and_cancellation_do_not_write()
    {
        var sourceInfo = Fixtures.LaptopSource();
        var plan = Assert.IsType<LayoutResult.Ok>(LayoutPlanner.Plan(sourceInfo, Fixtures.TargetDisk(60), new SequenceIds())).Plan;
        using var target = new MemoryBlockDevice(512, plan.Target.SizeBytes, 0xA5);
        var volumes = new ScriptedVolumes { Disk = new MemoryBlockDevice(512, sourceInfo.SizeBytes) };
        Assert.Throws<OperationRejectedException>(() =>
            new CloneEngine(new RecordingExtender(), new RecordingBoot(), new MemoryLog()).Execute(plan, target, volumes, "no", null, CancellationToken.None));
        using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(new CancellationToken(canceled: true));
        Assert.Throws<CopyCancelledException>(() =>
            new CloneEngine(new RecordingExtender(), new RecordingBoot(), new MemoryLog()).Execute(plan, target, volumes, "ERASE", null, cancelled.Token));
        Assert.All(target.Bytes, value => Assert.Equal(0xA5, value));
    }

    [Fact]
    public void Io_failure_names_the_phase_and_the_log()
    {
        var sourceInfo = Fixtures.LaptopSource();
        using var source = new MemoryBlockDevice(512, sourceInfo.SizeBytes);
        var windows = sourceInfo.Partitions.Single(partition => partition.ContainsWindows);
        SectorIo.Write(source, windows.OffsetBytes, NtfsBootSector.Create(512, 8, windows.LengthBytes / 512, 4, 2, 1).Bytes);
        var plan = Assert.IsType<LayoutResult.Ok>(LayoutPlanner.Plan(sourceInfo, Fixtures.TargetDisk(60), new SequenceIds())).Plan;
        var target = new ThrowingDisk(plan.Target.SizeBytes);
        var volumes = new ScriptedVolumes { Disk = source };
        volumes.Shadowed.Add(windows.Number);
        volumes.Bitmaps[windows.Number] = Fixtures.Bitmap(5120, 0, 4);
        var error = Assert.Throws<DiskIoException>(() =>
            new CloneEngine(new RecordingExtender(), new RecordingBoot(), new MemoryLog()).Execute(plan, target, volumes, "ERASE", null, CancellationToken.None));
        Assert.Contains("partition table", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("memory.log", error.Message);
        Assert.True(error.TargetWasModified);
        Assert.Contains("not ready", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Windows_volume_without_a_shadow_copy_is_refused()
    {
        var sourceInfo = Fixtures.LaptopSource();
        using var source = new MemoryBlockDevice(512, sourceInfo.SizeBytes);
        var windows = sourceInfo.Partitions.Single(partition => partition.ContainsWindows);
        SectorIo.Write(source, windows.OffsetBytes, NtfsBootSector.Create(512, 8, windows.LengthBytes / 512, 4, 2, 1).Bytes);
        var plan = Assert.IsType<LayoutResult.Ok>(LayoutPlanner.Plan(sourceInfo, Fixtures.TargetDisk(60), new SequenceIds())).Plan;
        using var target = new MemoryBlockDevice(512, plan.Target.SizeBytes, 0xA5);
        var volumes = new ScriptedVolumes { Disk = source };
        volumes.Bitmaps[windows.Number] = Fixtures.Bitmap(8, 0);
        var error = Assert.Throws<OperationRejectedException>(() =>
            new CloneEngine(new RecordingExtender(), new RecordingBoot(), new MemoryLog()).Execute(plan, target, volumes, "ERASE", null, CancellationToken.None));
        Assert.Contains("shadow copy", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.All(target.Bytes, value => Assert.Equal(0xA5, value));
    }
}
