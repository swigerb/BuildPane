using System.Text.Json;
using BuildPane.Core.Abstractions;
using BuildPane.Core.Models;
using BuildPane.Core.Serialization;

namespace BuildPane.Core.Configuration;

public sealed class JsonConfigStore(IAppPaths paths) : IConfigStore
{
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> Gates = new(StringComparer.Ordinal);

    public async Task<BuildPaneConfig> LoadAsync(CancellationToken cancellationToken = default)
    {
        if (!File.Exists(paths.ConfigFile)) return new BuildPaneConfig();
        try
        {
            await using FileStream file = File.OpenRead(paths.ConfigFile);
            return Validate(await JsonSerializer.DeserializeAsync(file, DocumentJsonContext.Default.BuildPaneConfig, cancellationToken));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            throw new ConfigException(paths.ConfigFile, ["Could not read valid configuration."]);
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
            using var mutex = new System.Threading.Mutex(false, "BuildPaneConfig-" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(key))));
            bool owned = false;
            try
            {
                try { owned = mutex.WaitOne(); }
                catch (AbandonedMutexException) { owned = true; }
                cancellationToken.ThrowIfCancellationRequested();
                BuildPaneConfig current = await LoadAsync(cancellationToken);
                BuildPaneConfig changed = Validate(update(current));
                string temporary = paths.ConfigFile + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    await using (FileStream stream = new(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                        await JsonSerializer.SerializeAsync(stream, changed, DocumentJsonContext.Default.BuildPaneConfig, cancellationToken);
                    File.Move(temporary, paths.ConfigFile, true);
                }
                finally { if (File.Exists(temporary)) File.Delete(temporary); }
                return changed;
            }
            finally { if (owned) mutex.ReleaseMutex(); }
        }
        finally { gate.Release(); }
    }

    private BuildPaneConfig Validate(BuildPaneConfig? config)
    {
        if (config is null) throw new ConfigException(paths.ConfigFile, ["Configuration must be an object."]);
        IReadOnlyList<string> errors = ConfigValidator.Validate(config);
        if (errors.Count != 0) throw new ConfigException(paths.ConfigFile, errors);
        return config;
    }
}
