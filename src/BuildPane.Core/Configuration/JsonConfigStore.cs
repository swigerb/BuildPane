using System.Diagnostics;
using System.Text.Json;
using BuildPane.Core.Abstractions;
using BuildPane.Core.Models;
using BuildPane.Core.Serialization;

namespace BuildPane.Core.Configuration;

public sealed class JsonConfigStore : IConfigStore
{
    private readonly IAppPaths paths;
    private readonly TimeSpan retryWindow;

    public JsonConfigStore(IAppPaths paths) : this(paths, TimeSpan.FromSeconds(5)) { }

    internal JsonConfigStore(IAppPaths paths, TimeSpan retryWindow)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(retryWindow, TimeSpan.Zero);
        this.paths = paths;
        this.retryWindow = retryWindow;
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> Gates = new(StringComparer.Ordinal);

    public async Task<BuildPaneConfig> LoadAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            return await RetryAsync(async () =>
            {
                try
                {
                    await using FileStream file = new(paths.ConfigFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    return ReplaceOldDefaults(Validate(await JsonSerializer.DeserializeAsync(file, DocumentJsonContext.Default.BuildPaneConfig, cancellationToken)));
                }
                catch (FileNotFoundException) { return new BuildPaneConfig(); }
                catch (DirectoryNotFoundException) { return new BuildPaneConfig(); }
            }, cancellationToken);
        }
        catch (JsonException exception)
        {
            string position = exception.LineNumber is long line && exception.BytePositionInLine is long column
                ? $" at line {line + 1}, position {column + 1}" : "";
            throw new ConfigException(paths.ConfigFile, [$"Could not read valid configuration{position}."]);
        }
    }

    public async Task<BuildPaneConfig> UpdateAsync(Func<BuildPaneConfig, BuildPaneConfig> update, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(update);
        paths.EnsureCreated();
        string key = Path.GetFullPath(paths.ConfigFile);
        SemaphoreSlim gate = Gates.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            string lockPath = paths.ConfigFile + ".lock";
            FileStream? lease = null;
            try
            {
                lease = await RetryAsync(() => Task.FromResult(new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None)), cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                BuildPaneConfig current = await LoadAsync(cancellationToken);
                BuildPaneConfig changed = Validate(update(current));
                string temporary = paths.ConfigFile + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    await using (FileStream stream = new(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                        await JsonSerializer.SerializeAsync(stream, changed, DocumentJsonContext.Default.BuildPaneConfig, cancellationToken);
                    await RetryAsync(() =>
                    {
                        File.Move(temporary, paths.ConfigFile, true);
                        return Task.CompletedTask;
                    }, cancellationToken);
                }
                finally { if (File.Exists(temporary)) File.Delete(temporary); }
                return changed;
            }
            finally { lease?.Dispose(); }
        }
        finally { gate.Release(); }
    }

    private async Task<T> RetryAsync<T>(Func<Task<T>> action, CancellationToken cancellationToken)
    {
        var elapsed = Stopwatch.StartNew();
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try { return await action(); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                TimeSpan remaining = retryWindow - elapsed.Elapsed;
                if (remaining <= TimeSpan.Zero)
                    throw new ConfigException(paths.ConfigFile, ["Configuration file is in use or inaccessible."]);
                await Task.Delay(remaining < TimeSpan.FromMilliseconds(25) ? remaining : TimeSpan.FromMilliseconds(25), cancellationToken);
            }
        }
    }

    private async Task RetryAsync(Func<Task> action, CancellationToken cancellationToken)
    {
        await RetryAsync(async () => { await action(); return true; }, cancellationToken);
    }

    /// <summary>
    /// Every saved file contains the defaults of its time, so this exact pair means that nobody chose multipliers.
    /// The next update writes the new values.
    /// </summary>
    private static BuildPaneConfig ReplaceOldDefaults(BuildPaneConfig config)
    {
        MinuteMultipliers saved = config.Settings.MinuteMultipliers;
        if (saved is not { Windows: 1.67m, MacOS: 10.33m }) return config;
        MinuteMultipliers defaults = new();
        return config with { Settings = config.Settings with { MinuteMultipliers = saved with { Windows = defaults.Windows, MacOS = defaults.MacOS } } };
    }

    private BuildPaneConfig Validate(BuildPaneConfig? config)
    {
        if (config is null) throw new ConfigException(paths.ConfigFile, ["Configuration must be an object."]);
        IReadOnlyList<string> errors = ConfigValidator.Validate(config);
        if (errors.Count != 0) throw new ConfigException(paths.ConfigFile, errors);
        return config;
    }
}
