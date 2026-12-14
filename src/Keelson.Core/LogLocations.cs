namespace Keelson;

public static class LogLocations
{
    public static IEnumerable<string> Candidates(string? requested = null)
    {
        if (!string.IsNullOrWhiteSpace(requested))
            yield return requested;

        var programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        if (!string.IsNullOrWhiteSpace(programData))
            yield return Path.Combine(programData, "Keelson", "Logs");

        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrWhiteSpace(local))
            yield return Path.Combine(local, "Keelson", "Logs");

        var temp = Path.GetTempPath();
        if (!string.IsNullOrWhiteSpace(temp))
            yield return Path.Combine(temp, "Keelson", "Logs");

        var exeDirectory = ExeDirectory();
        if (!string.IsNullOrWhiteSpace(exeDirectory))
            yield return Path.Combine(exeDirectory, "KeelsonLogs");
    }

    public static string? FirstWritable(IEnumerable<string> candidates)
    {
        foreach (var candidate in candidates)
        {
            if (string.IsNullOrWhiteSpace(candidate))
                continue;
            try
            {
                Directory.CreateDirectory(candidate);
                var probe = Path.Combine(candidate, ".keelson-write-probe");
                File.WriteAllText(probe, "ok");
                File.Delete(probe);
                return candidate;
            }
            catch (Exception)
            {
                // Try the next location. A flash drive or ProgramData can refuse the write.
            }
        }

        return null;
    }

    public static string? WriteText(string filePrefix, string text)
    {
        var folder = FirstWritable(Candidates());
        if (folder is null)
            return null;
        var path = Path.Combine(folder, $"{filePrefix}-{DateTime.Now:yyyyMMdd-HHmmss-fff}.log");
        File.WriteAllText(path, text);
        return path;
    }

    public static string? ExeDirectory()
    {
        var path = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(path))
            return null;
        return Path.GetDirectoryName(path);
    }
}
