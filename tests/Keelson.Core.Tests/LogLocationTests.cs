namespace Keelson.Tests;

public class LogLocationTests
{
    [Fact]
    public void First_writable_directory_skips_locations_that_reject_the_write()
    {
        var root = Path.Combine(Path.GetTempPath(), "keelson-logs-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var blocked = Path.Combine(root, "not-a-directory");
        var allowed = Path.Combine(root, "allowed");
        File.WriteAllText(blocked, "occupied");
        try
        {
            var chosen = LogLocations.FirstWritable(new[] { blocked, allowed });
            Assert.Equal(allowed, chosen);
            Assert.True(Directory.Exists(allowed));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Candidates_include_temp_and_can_omit_a_blank_request()
    {
        var names = LogLocations.Candidates("  ").ToArray();
        Assert.Contains(names, name => name.Contains("Keelson", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(names, name => name.StartsWith(Path.GetTempPath(), StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Startup_trace_numbers_lines_in_order_and_flushes_them()
    {
        var root = Path.Combine(Path.GetTempPath(), "keelson-trace-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var log = new FileOperationLog(root);
            var trace = new StartupTrace(log);
            trace.Mark("process start pid=1 parent=2");
            trace.Mark("elevation elevated=true");
            log.Dispose();
            var text = File.ReadAllText(log.FilePath);
            var first = text.IndexOf("01 process start", StringComparison.Ordinal);
            var second = text.IndexOf("02 elevation elevated=true", StringComparison.Ordinal);
            Assert.True(first >= 0);
            Assert.True(second > first);
            Assert.DoesNotContain("Keelson log opened", text, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}