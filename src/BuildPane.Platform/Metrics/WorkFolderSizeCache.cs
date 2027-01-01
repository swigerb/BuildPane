namespace BuildPane.Platform.Metrics;

internal sealed class WorkFolderSizeCache : IDisposable
{
    private readonly TimeProvider time;
    // A scan reads every folder, which is noticeable on a laptop. Between jobs, little changes.
    internal static readonly TimeSpan IdleInterval = TimeSpan.FromMinutes(30);
    private readonly TimeSpan interval;
    private IReadOnlyCollection<string> working = [];
    private readonly CancellationTokenSource cancellation = new();
    private readonly object gate = new();
    private readonly Dictionary<string, Entry> entries = new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    private readonly Queue<string> queue = new();
    private readonly HashSet<string> queued = new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    private string? active;
    private Task? running;

    internal WorkFolderSizeCache(TimeProvider time, TimeSpan? interval = null)
    {
        this.time = time;
        this.interval = interval ?? TimeSpan.FromSeconds(30);
    }

    internal void SetActive(IReadOnlyList<string> paths)
    {
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        HashSet<string> next = new(paths.Select(Path.GetFullPath), comparer);
        lock (gate)
        {
            // The job may have left files behind, or removed some, since the last scan.
            foreach (string ended in working)
                if (!next.Contains(ended) && entries.TryGetValue(ended, out Entry? entry)) entry.Changed = true;
            working = next;
        }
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
            foreach (string name in names)
            {
                if (!entries.TryGetValue(name, out Entry? entry)) entries.Add(name, entry = new());
                if (Due(name, entry) &&
                    (active is null || !comparer.Equals(active, name)) && queued.Add(name)) queue.Enqueue(name);
            }
            if (running is null && queue.Count > 0) running = Task.Run(MeasureAsync, cancellation.Token);
            long? total = null;
            foreach (string name in names)
            {
                if (names.Any(other => !comparer.Equals(name, other) && name.StartsWith(
                    other.EndsWith(Path.DirectorySeparatorChar) ? other : other + Path.DirectorySeparatorChar, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))) continue;
                if (entries[name].Size is { } size) total = (total ?? 0) + size;
            }
            return total;
        }
    }

    private bool Due(string path, Entry entry)
    {
        if (entry.Measured is not { } measured) return true;
        TimeSpan age = time.GetElapsedTime(measured);
        if (age < interval) return false;
        // Cleaning removes checkouts, which shows in the folder itself, or up to two levels below (repo/repo) if a file in it could not be removed.
        return entry.Changed || age >= IdleInterval || working.Contains(path) || entry.Written != Written(path);
    }

    private static readonly EnumerationOptions TwoLevels = new() { RecurseSubdirectories = true, MaxRecursionDepth = 1, AttributesToSkip = FileAttributes.ReparsePoint };

    private static DateTime? Written(string path)
    {
        try { return new DirectoryInfo(path).EnumerateDirectories("*", TwoLevels).Select(directory => directory.LastWriteTimeUtc).Append(Directory.GetLastWriteTimeUtc(path)).Max(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException) { return null; }
    }

    private async Task MeasureAsync()
    {
        while (true)
        {
            string path;
            lock (gate)
            {
                if (queue.Count == 0) { running = null; return; }
                path = queue.Dequeue();
                queued.Remove(path);
                active = path;
                entries[path].Changed = false;
                entries[path].Written = Written(path);
            }
            try
            {
                long? result = await WorkFolderScanner.MeasureAsync([path], cancellation.Token);
                lock (gate) { entries[path].Size = result; }
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { return; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
            finally
            {
                lock (gate)
                {
                    entries[path].Measured = time.GetTimestamp();
                    active = null;
                }
            }
        }
    }

    public void Dispose() => cancellation.Cancel();

    private sealed class Entry
    {
        internal long? Size { get; set; }
        internal long? Measured { get; set; }
        internal DateTime? Written { get; set; }
        internal bool Changed { get; set; }
    }
}
