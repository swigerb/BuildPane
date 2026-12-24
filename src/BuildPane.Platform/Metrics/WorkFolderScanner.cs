namespace BuildPane.Platform.Metrics;

public static class WorkFolderScanner
{
    public static Task<long?> MeasureAsync(IReadOnlyList<string> paths, CancellationToken cancellationToken = default) =>
        Task.Factory.StartNew(async () =>
        {
            Thread thread = Thread.CurrentThread;
            ThreadPriority previous = thread.Priority;
            try
            {
                try { thread.Priority = ThreadPriority.Lowest; }
                catch (Exception e) when (e is PlatformNotSupportedException or InvalidOperationException) { }
                return await ScanAsync(paths, cancellationToken);
            }
            finally { if (thread.Priority != previous) thread.Priority = previous; }
        }, cancellationToken, TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap();

    private static async Task<long?> ScanAsync(IReadOnlyList<string> paths, CancellationToken cancellationToken)
    {
        var pending = new Stack<string>();
        var seen = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (string path in paths)
        {
            if (string.IsNullOrWhiteSpace(path)) continue;
            try { pending.Push(Path.GetFullPath(path)); }
            catch (Exception e) when (e is ArgumentException or NotSupportedException or System.Security.SecurityException) { }
        }
        long total = 0;
        bool measured = false;
        int entries = 0;
        while (pending.TryPop(out string? path))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var attributes = File.GetAttributes(path);
                if ((attributes & FileAttributes.ReparsePoint) != 0 || !seen.Add(path)) continue;
                if ((attributes & FileAttributes.Directory) == 0)
                {
                    if (File.Exists(path)) { total = checked(total + new FileInfo(path).Length); measured = true; }
                    continue;
                }
                bool readable = false;
                try
                {
                    foreach (string child in Directory.EnumerateFileSystemEntries(path))
                    {
                        readable = true;
                        pending.Push(child);
                        if (++entries % 128 == 0) await Task.Delay(1, cancellationToken);
                    }
                    readable = true;
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
                if (readable) measured = true;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
            catch (ArgumentException) { }
        }
        return measured ? total : null;
    }
}
