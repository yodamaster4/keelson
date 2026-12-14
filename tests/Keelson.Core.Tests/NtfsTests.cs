namespace Keelson.Tests;

public class NtfsTests
{
    [Fact]
    public void Boot_sector_checksum_ignores_its_own_field_and_tracks_edits()
    {
        var boot = NtfsBootSector.Create(512, 8, 40960, 4, 2, 0x1111);
        Assert.True(boot.IsValid);
        Assert.Equal(NtfsBootSector.Checksum(boot.Bytes), BitConverter.ToUInt32(boot.Bytes, 0x50));
        var changed = boot.WithVolumeSerial(0x2222).WithTotalSectors(1000);
        Assert.Equal(0x2222UL, changed.VolumeSerial);
        Assert.Equal(1000UL, changed.TotalSectors);
        Assert.Equal(NtfsBootSector.Checksum(changed.Bytes), BitConverter.ToUInt32(changed.Bytes, 0x50));
        var broken = changed.Bytes.ToArray();
        broken[0x50] ^= 0xFF;
        Assert.NotEqual(NtfsBootSector.Checksum(broken), BitConverter.ToUInt32(broken, 0x50));
    }

    [Fact]
    public void File_record_fixups_round_trip_and_object_id_can_be_replaced()
    {
        var original = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee");
        var onDisk = Fixtures.ObjectRecord(original);
        Assert.True(NtfsFileRecord.TryParse(onDisk, out var record, out var error), error);
        var id = new byte[16];
        Assert.True(record.TryReadResident(NtfsIdentity.ObjectIdAttribute, id));
        Assert.Equal(original, new Guid(id));
        var replacement = Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");
        Assert.True(record.TryReplaceResident(NtfsIdentity.ObjectIdAttribute, replacement.ToByteArray()));
        Assert.True(NtfsFileRecord.TryParse(record.ToOnDisk(), out var again, out error), error);
        Assert.True(again.TryReadResident(NtfsIdentity.ObjectIdAttribute, id));
        Assert.Equal(replacement, new Guid(id));
    }

    [Fact]
    public void Shrink_refuses_a_used_cluster_past_the_new_end()
    {
        var boot = NtfsBootSector.Create(512, 8, 20UL * Fixtures.Mb / 512, 4, 2, 1);
        var bitmap = Fixtures.Bitmap(5120, 0, 1, 2, 4, 5, 6, 20, 4000);
        var verdict = NtfsShrink.Check(boot, bitmap, 12UL * Fixtures.Mb, Head(boot));
        Assert.False(verdict.IsSafe);
        Assert.Contains("Nothing was written", verdict.Reason);
    }

    [Fact]
    public void Shrink_accepts_metadata_that_fits_and_patches_the_bitmap_record()
    {
        var boot = NtfsBootSector.Create(512, 8, 20UL * Fixtures.Mb / 512, 4, 2, 1);
        var bitmap = Fixtures.Bitmap(5120, 0, 1, 2, 4, 5, 6, 20);
        var verdict = NtfsShrink.Check(boot, bitmap, 12UL * Fixtures.Mb, Head(boot));
        Assert.True(verdict.IsSafe, verdict.Reason);
        Assert.NotNull(verdict.PatchedBitmapRecord);
        Assert.True(NtfsFileRecord.TryParse(verdict.PatchedBitmapRecord, out var record, out var error), error);
        Assert.True(record.TryReadDataRuns(out var runs, out error), error);
        var only = Assert.Single(runs);
        Assert.Equal(6, only.Lcn);
        Assert.Equal(1UL, only.Clusters);
    }

    private static byte[] Head(NtfsBootSector boot)
    {
        var head = new byte[boot.FileRecordSize * 8];
        Fixtures.DataRecord(4, 2, boot.BytesPerCluster, 2UL * (ulong)boot.BytesPerCluster).CopyTo(head, 0);
        var oldBitmapBytes = (20UL * Fixtures.Mb / 4096 + 7) / 8;
        Fixtures.DataRecord(6, 1, boot.BytesPerCluster, oldBitmapBytes).CopyTo(head, 6 * boot.FileRecordSize);
        return head;
    }
}
