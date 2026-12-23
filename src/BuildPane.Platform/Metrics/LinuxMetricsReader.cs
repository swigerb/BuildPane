using System.Globalization;

namespace BuildPane.Platform.Metrics;

internal static class LinuxMetricsReader
{
    internal static (long Idle, long Total)? Cpu() => ParseCpu(Read("/proc/stat"));

    internal static (long Idle, long Total)? ParseCpu(string? data)
    {
        string? line = data?.Split('\n').FirstOrDefault(x => x.StartsWith("cpu ", StringComparison.Ordinal));
        if (line is null) return null;
        string[] fields = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (fields.Length < 5) return null;
        long[] values = new long[fields.Length - 1];
        for (int i = 0; i < values.Length; i++)
            if (!long.TryParse(fields[i + 1], NumberStyles.None, CultureInfo.InvariantCulture, out values[i])) return null;
        long total = 0;
        foreach (long value in values)
        {
            if (value < 0 || long.MaxValue - total < value) return null;
            total += value;
        }
        if (values.Length > 4 && long.MaxValue - values[3] < values[4]) return null;
        return (values[3] + (values.Length > 4 ? values[4] : 0), total);
    }

    internal static (long? Used, long? Total) Memory() => ParseMemory(Read("/proc/meminfo"));

    internal static (long? Used, long? Total) ParseMemory(string? data)
    {
        if (data is null) return (null, null);
        var values = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (string line in data.Split('\n'))
        {
            string[] fields = line.Split(':', 2);
            if (fields.Length != 2) continue;
            string[] value = fields[1].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (value.Length > 0 && long.TryParse(value[0], NumberStyles.None, CultureInfo.InvariantCulture, out long number))
                values[fields[0]] = number * 1024;
        }
        if (!values.TryGetValue("MemTotal", out long total)) return (null, null);
        if (values.TryGetValue("MemAvailable", out long available)) return (Math.Max(0, total - available), total);
        if (values.TryGetValue("MemFree", out long free))
        {
            values.TryGetValue("Buffers", out long buffers);
            values.TryGetValue("Cached", out long cached);
            return (Math.Max(0, total - free - buffers - cached), total);
        }
        return (null, total);
    }

    private static string? Read(string path)
    {
        try { return File.ReadAllText(path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException) { return null; }
    }
}
