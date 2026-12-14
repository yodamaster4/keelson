namespace Keelson;

public static class WindowsInstall
{
    public static IReadOnlyList<string> CandidatePaths(string? driveLetter, string? volumePath)
    {
        var paths = new List<string>(2);
        var root = DriveRoot(driveLetter);
        if (root is not null)
            paths.Add(root + @"Windows\System32\ntoskrnl.exe");
        var volume = VolumeRoot(volumePath);
        if (volume is not null)
            paths.Add(volume + @"Windows\System32\ntoskrnl.exe");
        return paths;
    }

    public static bool Contains(string? driveLetter, string? volumePath, Func<string, bool> exists)
    {
        foreach (var path in CandidatePaths(driveLetter, volumePath))
        {
            if (exists(path))
                return true;
        }

        return false;
    }

    public static string? DriveRoot(string? driveLetter)
    {
        if (string.IsNullOrWhiteSpace(driveLetter))
            return null;
        var trimmed = driveLetter.Trim().TrimEnd('\\', '/');
        if (trimmed.Length == 1 && char.IsLetter(trimmed[0]))
            return char.ToUpperInvariant(trimmed[0]) + @":\";
        if (trimmed.Length >= 2 && char.IsLetter(trimmed[0]) && trimmed[1] == ':')
            return char.ToUpperInvariant(trimmed[0]) + @":\";
        return null;
    }

    public static string? VolumeRoot(string? volumePath)
    {
        if (string.IsNullOrWhiteSpace(volumePath))
            return null;
        var trimmed = volumePath.Trim();
        if (!trimmed.Contains("Volume{", StringComparison.OrdinalIgnoreCase))
            return null;
        return trimmed.EndsWith('\\') ? trimmed : trimmed + '\\';
    }

    public static IReadOnlyList<PartitionInfo> WithRunningSystemMarked(IReadOnlyList<PartitionInfo> partitions)
    {
        if (partitions.Any(partition => partition.ContainsWindows))
            return partitions;
        var index = -1;
        for (var i = 0; i < partitions.Count; i++)
        {
            if (!partitions[i].IsRunningSystemVolume)
                continue;
            index = i;
            break;
        }

        if (index < 0)
            return partitions;
        var marked = partitions[index] with { ContainsWindows = true };
        marked = marked with
        {
            Role = PartitionClassifier.Classify(marked),
            Name = PartitionClassifier.DisplayName(marked)
        };
        var copy = partitions.ToArray();
        copy[index] = marked;
        return copy;
    }
}
