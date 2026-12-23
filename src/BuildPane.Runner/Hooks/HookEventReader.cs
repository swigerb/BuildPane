using System.Runtime.CompilerServices;
using System.Text.Json;
using BuildPane.Core.Abstractions;
using BuildPane.Core.Models;
using BuildPane.Core.Serialization;

namespace BuildPane.Runner.Hooks;

public sealed class HookEventReader(IAppPaths paths, TimeProvider time) : IHookEventReader
{
    public async IAsyncEnumerable<HookEvent> ReadAllAsync(string runnerId, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        string directory = Path.Combine(paths.EventsDirectory, runnerId);
        using PeriodicTimer timer = new(TimeSpan.FromMilliseconds(250), time);
        while (!cancellationToken.IsCancellationRequested)
        {
            if (Directory.Exists(directory))
            {
                List<HookEvent> events = [];
                foreach (string file in Directory.EnumerateFiles(directory, "*.json").OrderBy(File.GetCreationTimeUtc))
                {
                    HookEvent? value = null;
                    try
                    {
                        if (new FileInfo(file).Length > 65536) { File.Delete(file); continue; }
                        await using FileStream stream = new(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                        value = await JsonSerializer.DeserializeAsync(stream, WireJsonContext.Default.HookEvent, cancellationToken);
                    }
                    catch (Exception exception) when (exception is JsonException or IOException or UnauthorizedAccessException) { }
                    finally { try { File.Delete(file); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
                    if (value is not null && value.SchemaVersion == HookEvent.CurrentSchemaVersion && value.RunnerId == runnerId && Enum.IsDefined(value.Kind))
                        events.Add(value);
                }
                foreach (HookEvent value in events) yield return value;
            }
            if (!await timer.WaitForNextTickAsync(cancellationToken)) yield break;
        }
    }
}
