namespace BuildPane.Platform.Metrics;

internal sealed class WorkFolderSizeCache : IDisposable
{
    private readonly TimeProvider time;
    private readonly TimeSpan interval;
    private readonly CancellationTokenSource cancellation = new();
    private readonly object gate = new();
    private string[] paths = [];
    private long? size;
    private long? measured;
    private Task? running;

    internal WorkFolderSizeCache(TimeProvider time, TimeSpan? interval = null)
    {
        this.time = time;
        this.interval = interval ?? TimeSpan.FromSeconds(30);
    }

    internal long? Get(IReadOnlyList<string> requested)
    {
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var normalized = new List<string>();
        foreach (string path in requested)
        {
            if (string.IsNullOrWhiteSpace(path)) continue;
            try { normalized.Add(Path.GetFullPath(path)); }
            catch (Exception e) when (e is ArgumentException or NotSupportedException or System.Security.SecurityException) { }
        }
        string[] names = normalized.Distinct(comparer).Order(StringComparer.Ordinal).ToArray();
        lock (gate)
        {
            if (!paths.SequenceEqual(names, comparer))
            {
                paths = names;
                size = null;
                measured = null;
            }
            if (names.Length == 0) return null;
            if (running is null && (measured is null || time.GetElapsedTime(measured.Value) >= interval))
            {
                running = Task.Run(() => MeasureAsync(names), cancellation.Token);
            }
            return size;
        }
    }

    private async Task MeasureAsync(string[] requested)
    {
        try
        {
            long? result = await WorkFolderScanner.MeasureAsync(requested, cancellation.Token);
            lock (gate)
            {
                if (paths.SequenceEqual(requested, OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal))
                {
                    size = result;
                    measured = time.GetTimestamp();
                }
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
        finally { lock (gate) { if (paths.SequenceEqual(requested, OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal)) measured = time.GetTimestamp(); running = null; } }
    }

    public void Dispose() => cancellation.Cancel();
}
