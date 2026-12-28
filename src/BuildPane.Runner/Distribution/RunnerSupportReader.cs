using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using BuildPane.Core.Abstractions;
using BuildPane.Core.Models;

namespace BuildPane.Runner.Distribution;

/// <summary>Finds out until when GitHub gives jobs to installed runner versions. Asks once a day for each version.</summary>
public sealed class RunnerSupportReader(IGitHubClient github, IAppPaths paths, TimeProvider time) : IDisposable
{
    internal static readonly TimeSpan Interval = TimeSpan.FromDays(1);

    /// <summary>Someone may sign in to the GitHub CLI later.</summary>
    internal static readonly TimeSpan RetryInterval = TimeSpan.FromHours(1);

    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly string file = Path.Combine(paths.StateDirectory, "runner-support.json");
    private Dictionary<string, Entry> memory = [];

    public void Dispose() => gate.Dispose();

    /// <summary>Leaves out runners whose version or its end is not known. Only throws when canceled.</summary>
    public async Task<IReadOnlyList<RunnerSupport>> ReadAsync(IEnumerable<RunnerProfile> runners, CancellationToken cancellationToken = default)
    {
        await gate.WaitAsync(cancellationToken);
        bool changed = false;
        try
        {
            foreach ((string key, Entry entry) in await LoadAsync(cancellationToken))
                if (!memory.TryGetValue(key, out Entry? known) || known.CheckedAt < entry.CheckedAt) memory[key] = entry;
            List<RunnerSupport> found = [];
            foreach (var group in runners.Select(runner => (Runner: runner, Version: InstalledVersion(runner.InstallDirectory))).Where(item => item.Version is not null)
                .GroupBy(item => new Uri(item.Runner.GitHubUrl).Host.ToLowerInvariant() + "/" + item.Version))
            {
                DateTimeOffset now = time.GetUtcNow();
                if (!memory.TryGetValue(group.Key, out Entry? entry) || entry.CheckedAt > now || now - entry.CheckedAt >= (entry.Answered ? Interval : RetryInterval))
                {
                    RunnerVersionSupport? support = null;
                    // The end is the same everywhere, but the account may be allowed to ask for only some of them.
                    foreach (var (runner, version) in group.DistinctBy(item => item.Runner.Target, StringComparer.OrdinalIgnoreCase).Take(2))
                        if ((support = await github.GetRunnerVersionSupportAsync(runner.Scope, runner.Target, runner.GitHubUrl, version!, cancellationToken)) is not null) break;
                    // An earlier answer is better than none.
                    memory[group.Key] = entry = new(now, support is null ? entry?.EndsAt : support.EndsAt, support is not null);
                    changed = true;
                }
                if (entry.EndsAt is { } end) found.AddRange(group.Select(item => new RunnerSupport(item.Runner.Id, item.Version!, end)));
            }
            return found;
        }
        finally
        {
            // Also when time ran out, or the next call would wait for the same answers again.
            try { if (changed) await SaveAsync(); }
            finally { gate.Release(); }
        }
    }

    internal static string? InstalledVersion(string directory)
    {
        try { return AssemblyName.GetAssemblyName(Path.Combine(directory, "bin", "Runner.Listener.dll")).Version?.ToString(3); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or BadImageFormatException or System.Security.SecurityException) { return null; }
    }

    private async Task<Dictionary<string, Entry>> LoadAsync(CancellationToken cancellationToken)
    {
        try
        {
            await using FileStream stream = new(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            Dictionary<string, Entry> saved = await JsonSerializer.DeserializeAsync(stream, RunnerSupportJsonContext.Default.DictionaryStringEntry, cancellationToken) ?? [];
            return saved.Where(item => item.Value is not null).ToDictionary();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException) { return []; }
    }

    private async Task SaveAsync()
    {
        // Versions that are no longer installed anywhere drop out after a while.
        memory = memory.Where(item => time.GetUtcNow() - item.Value.CheckedAt < TimeSpan.FromDays(30)).ToDictionary();
        string temporary = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(paths.StateDirectory);
            await using (FileStream stream = new(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                await JsonSerializer.SerializeAsync(stream, memory, RunnerSupportJsonContext.Default.DictionaryStringEntry);
            File.Move(temporary, file, true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        finally
        {
            try { File.Delete(temporary); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <param name="Answered">False when GitHub could not be asked.</param>
    internal sealed record Entry(DateTimeOffset CheckedAt, DateTimeOffset? EndsAt, bool Answered);
}

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(Dictionary<string, RunnerSupportReader.Entry>))]
internal sealed partial class RunnerSupportJsonContext : JsonSerializerContext;
