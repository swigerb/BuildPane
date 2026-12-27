using BuildPane.Runner.Provisioning;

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

    // The runner applies the lines in order, so the last one counts.
    internal static string? Get(string[] lines, string key) => lines.LastOrDefault(line => line.StartsWith(key + "=", StringComparison.Ordinal))?.Split('=', 2)[1];

    internal static async Task WriteAsync(string directory, string[] lines, CancellationToken cancellationToken = default)
    {
        string path = Path.Combine(directory, ".env"), temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllLinesAsync(temporary, lines, cancellationToken);
            await WindowsFileRetry.RunAsync(() => File.Move(temporary, path, true), cancellationToken);
        }
        finally
        {
            if (File.Exists(temporary))
                await WindowsFileRetry.RunAsync(() => File.Delete(temporary), CancellationToken.None);
        }
    }

    internal static string[] Replace(string[] lines, string key, string? value)
    {
        List<string> result = lines.Where(line => !line.StartsWith(key + "=", StringComparison.Ordinal)).ToList();
        if (value is not null) result.Add(key + "=" + value);
        return result.ToArray();
    }
}
