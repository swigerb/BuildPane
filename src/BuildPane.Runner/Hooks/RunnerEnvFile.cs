namespace BuildPane.Runner.Hooks;

internal static class RunnerEnvFile
{
    internal const string Started = "ACTIONS_RUNNER_HOOK_JOB_STARTED";
    internal const string Completed = "ACTIONS_RUNNER_HOOK_JOB_COMPLETED";

    internal static string[] Read(string directory)
    {
        string path = Path.Combine(directory, ".env");
        return File.Exists(path) ? File.ReadAllLines(path) : [];
    }

    internal static string? Get(string[] lines, string key) => lines.FirstOrDefault(line => line.StartsWith(key + "=", StringComparison.Ordinal))?.Split('=', 2)[1];

    internal static void Write(string directory, string[] lines)
    {
        string path = Path.Combine(directory, ".env"), temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try { File.WriteAllLines(temporary, lines); File.Move(temporary, path, true); }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    internal static string[] Replace(string[] lines, string key, string? value)
    {
        List<string> result = lines.Where(line => !line.StartsWith(key + "=", StringComparison.Ordinal)).ToList();
        if (value is not null) result.Add(key + "=" + value);
        return result.ToArray();
    }
}
