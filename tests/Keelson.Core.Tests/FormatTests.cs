using System.Text;

namespace Keelson.Tests;

public class FormatTests
{
    [Fact]
    public void Crc32_matches_the_standard_vector()
    {
        var crc = Crc32.Compute(Encoding.ASCII.GetBytes("123456789"));
        Assert.Equal(0xCBF43926u, crc);
    }

    [Fact]
    public void Control_codes_match_the_published_numbers()
    {
        Assert.Equal(0x000700A0u, ControlCodes.DiskGetDriveGeometryEx);
        Assert.Equal(0x0007405Cu, ControlCodes.DiskGetLengthInfo);
        Assert.Equal(0x00070050u, ControlCodes.DiskGetDriveLayoutEx);
        Assert.Equal(0x0007C054u, ControlCodes.DiskSetDriveLayoutEx);
        Assert.Equal(0x0007C058u, ControlCodes.DiskCreateDisk);
        Assert.Equal(0x00070140u, ControlCodes.DiskUpdateProperties);
        Assert.Equal(0x0007C0F4u, ControlCodes.DiskSetDiskAttributes);
        Assert.Equal(0x00560000u, ControlCodes.VolumeGetDiskExtents);
        Assert.Equal(0x0009006Fu, ControlCodes.FsctlGetVolumeBitmap);
        Assert.Equal(0x00090018u, ControlCodes.FsctlLockVolume);
        Assert.Equal(0x0009001Cu, ControlCodes.FsctlUnlockVolume);
        Assert.Equal(0x00090020u, ControlCodes.FsctlDismountVolume);
        Assert.Equal(0x000900F0u, ControlCodes.FsctlExtendVolume);
    }

    [Theory]
    [InlineData(512)]
    [InlineData(4096)]
    public void Gpt_round_trip_keeps_ids_and_rejects_a_bad_checksum(int sectorSize)
    {
        var diskSize = 32UL * 1024 * 1024;
        using var disk = new MemoryBlockDevice(sectorSize, diskSize, 0xFF);
        var partition = new GptPartition
        {
            TypeId = GptTypes.BasicData,
            UniqueId = Guid.Parse("22222222-2222-2222-2222-222222222222"),
            FirstLba = (1024UL * 1024) / (ulong)sectorSize,
            LastLba = (16UL * 1024 * 1024) / (ulong)sectorSize - 1,
            Attributes = 0x8000000000000001,
            Name = "Keelson"
        };
        var gpt = new GptDisk
        {
            SectorSize = sectorSize,
            DiskSizeBytes = diskSize,
            DiskId = Guid.Parse("33333333-3333-3333-3333-333333333333"),
            MbrSignature = 0xA1B2C3D4,
            Partitions = new[] { partition }
        };

        GptCodec.Write(disk, gpt);
        var read = GptCodec.Read(disk);
        Assert.Equal(gpt.DiskId, read.DiskId);
        Assert.Equal(gpt.MbrSignature, read.MbrSignature);
        var only = Assert.Single(read.Partitions);
        Assert.Equal(partition.UniqueId, only.UniqueId);
        Assert.Equal(partition.TypeId, only.TypeId);
        Assert.Equal(partition.FirstLba, only.FirstLba);
        Assert.Equal(partition.LastLba, only.LastLba);
        Assert.Equal(partition.Attributes, only.Attributes);
        Assert.Equal("Keelson", only.Name);
        Assert.Equal(0xEE, disk.Bytes[0x1C2]);
        Assert.Equal(0x55, disk.Bytes[0x1FE]);
        Assert.Equal(0xAA, disk.Bytes[0x1FF]);
        Assert.Equal(0xFF, disk.Bytes[(int)(20UL * 1024 * 1024)]);

        disk.Bytes[sectorSize] ^= 0xFF;
        var fromBackup = GptCodec.Read(disk);
        Assert.Equal(gpt.DiskId, fromBackup.DiskId);

        var last = (int)(diskSize - (ulong)sectorSize);
        disk.Bytes[last] ^= 0xFF;
        Assert.Throws<InvalidDataException>(() => GptCodec.Read(disk));
    }

    [Fact]
    public void Drive_layout_image_places_the_disk_id_and_partition_type()
    {
        var gpt = new GptDisk
        {
            SectorSize = 512,
            DiskSizeBytes = 64UL * 1024 * 1024,
            DiskId = Guid.Parse("44444444-4444-4444-4444-444444444444"),
            MbrSignature = 1,
            Partitions = new[]
            {
                new GptPartition
                {
                    TypeId = GptTypes.EfiSystem,
                    UniqueId = Guid.Parse("55555555-5555-5555-5555-555555555555"),
                    FirstLba = 2048,
                    LastLba = 4095,
                    Attributes = 1,
                    Name = "EFI"
                }
            }
        };

        var image = DriveLayoutImage.Build(gpt);
        Assert.Equal(1u, BitConverter.ToUInt32(image, 0));
        var id = new Guid(image.AsSpan(8, 16));
        Assert.Equal(gpt.DiskId, id);
        var entry = DriveLayoutImage.HeaderSize;
        Assert.Equal(GptTypes.EfiSystem, new Guid(image.AsSpan(entry + 32, 16)));
        Assert.Equal(2048L * 512, BitConverter.ToInt64(image, entry + 8));
        var create = DriveLayoutImage.CreateDisk(gpt.DiskId);
        Assert.Equal(gpt.DiskId, new Guid(create.AsSpan(4, 16)));
        Assert.Equal(128u, BitConverter.ToUInt32(create, 20));
    }

    [Fact]
    public void Cluster_map_reads_the_least_significant_bit_first_and_merges_runs()
    {
        var bitmap = new byte[] { 0b0000_0111, 0b1000_0000 };
        Assert.True(ClusterMap.IsAllocated(bitmap, 0));
        Assert.True(ClusterMap.IsAllocated(bitmap, 2));
        Assert.False(ClusterMap.IsAllocated(bitmap, 3));
        Assert.True(ClusterMap.IsAllocated(bitmap, 15));
        var runs = ClusterMap.UsedRuns(bitmap, 4096, 16);
        Assert.Equal(2, runs.Count);
        Assert.Equal((0UL, 3UL * 4096), runs[0]);
        Assert.Equal((15UL * 4096, 4096UL), runs[1]);
        Assert.Equal(16UL * 4096, ClusterMap.AllocatedEnd(bitmap, 4096, 16));
    }
}
