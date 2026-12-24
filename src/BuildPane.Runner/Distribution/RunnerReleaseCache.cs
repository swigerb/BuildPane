using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;
using BuildPane.Core.Abstractions;
using BuildPane.Core.Models;

namespace BuildPane.Runner.Distribution;

internal sealed class RunnerReleaseCache(IRunnerDownloader downloader, IAppPaths paths, TimeProvider time)
{
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Gates = new(StringComparer.Ordinal);
    private static readonly TimeSpan Interval = TimeSpan.FromDays(1);
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);
    private readonly string file = Path.Combine(paths.StateDirectory, "runner-release.json");
    private Entry? memory;

    internal async Task MonitorAsync(Action<string?> publish, CancellationToken token, Action<Exception>? failure = null)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                DateTimeOffset next = await CheckAsync(publish, token);
                TimeSpan delay = next - time.GetUtcNow();
                if (delay <= TimeSpan.Zero) delay = TimeSpan.FromMinutes(1);
                if (delay > Interval) delay = Interval;
                await Task.Delay(delay, time, token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception exception) when (exception is not OutOfMemoryException) { failure?.Invoke(exception); }
    }

    private async Task<DateTimeOffset> CheckAsync(Action<string?> publish, CancellationToken token)
    {
        DateTimeOffset now = time.GetUtcNow();
        string key = Path.GetFullPath(file);
        SemaphoreSlim gate = Gates.GetOrAdd(key, _ => new(1, 1));
        await gate.WaitAsync(token);
        try
        {
            using FileStream? lease = await LockAsync(token);
            if (lease is null) return now.AddMinutes(1);
            Entry? cached = await ReadAsync(token);
            if (cached is not null && (memory is null || cached.CheckedAt > memory.CheckedAt)) memory = cached;
            publish(memory?.Version);
            if (memory is not null && memory.CheckedAt <= now && now - memory.CheckedAt < Interval) return memory.CheckedAt + Interval;
            memory = new(now, memory?.Version);
            await WriteAsync(memory, token);
            using var timeout = new CancellationTokenSource(Timeout, time);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, timeout.Token);
            try
            {
                RunnerRelease release = await downloader.GetLatestReleaseAsync(linked.Token);
                if (!string.IsNullOrWhiteSpace(release.Version))
                {
                    memory = memory with { Version = release.Version };
                    await WriteAsync(memory, token);
                    publish(memory.Version);
                }
            }
            catch (Exception exception) when (exception is not OutOfMemoryException &&
                (exception is not OperationCanceledException || !token.IsCancellationRequested)) { }
            return now + Interval;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or System.Security.SecurityException)
        {
            return now.AddMinutes(1);
        }
        finally { gate.Release(); }
    }

    private async Task<FileStream?> LockAsync(CancellationToken token)
    {
        try
        {
            Directory.CreateDirectory(paths.StateDirectory);
            DateTimeOffset deadline = time.GetUtcNow().AddSeconds(6);
            while (true)
            {
                try { return new(file + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
                catch (IOException) when (time.GetUtcNow() < deadline) { await Task.Delay(TimeSpan.FromMilliseconds(50), time, token); }
                catch (IOException) { return null; }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return null; }
    }

    private async Task<Entry?> ReadAsync(CancellationToken token)
    {
        try
        {
            await using FileStream stream = new(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return await JsonSerializer.DeserializeAsync(stream, RunnerReleaseCacheJsonContext.Default.Entry, token);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    private async Task WriteAsync(Entry entry, CancellationToken token)
    {
        string temporary = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (FileStream stream = new(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                await JsonSerializer.SerializeAsync(stream, entry, RunnerReleaseCacheJsonContext.Default.Entry, token);
            File.Move(temporary, file, true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        finally
        {
            try { if (File.Exists(temporary)) File.Delete(temporary); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }
    }

    internal sealed record Entry(DateTimeOffset CheckedAt, string? Version);
}

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(RunnerReleaseCache.Entry))]
internal sealed partial class RunnerReleaseCacheJsonContext : JsonSerializerContext;
