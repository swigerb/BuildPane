namespace BuildPane.Platform.Metrics;

public static class WorkFolderScanner
{
    public static Task<long?> MeasureAsync(IReadOnlyList<string> paths, CancellationToken cancellationToken = default) =>
        Task.Factory.StartNew(() =>
        {
            Thread thread = Thread.CurrentThread;
            ThreadPriority? previous = null;
            try
            {
                try { previous = thread.Priority; thread.Priority = ThreadPriority.Lowest; }
                catch (Exception e) when (e is PlatformNotSupportedException or InvalidOperationException) { }
                return Scan(paths, cancellationToken);
            }
            finally { if (previous is { } priority && thread.Priority != priority) thread.Priority = priority; }
        }, cancellationToken, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    private static long? Scan(IReadOnlyList<string> paths, CancellationToken cancellationToken)
    {
        var pending = new Stack<(string Path, bool Configured)>();
        var seen = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (string path in paths)
        {
            if (string.IsNullOrWhiteSpace(path)) continue;
            try { pending.Push((Path.GetFullPath(path), true)); }
            catch (Exception e) when (e is ArgumentException or NotSupportedException or System.Security.SecurityException) { }
        }
        long total = 0;
        bool measured = false;
        int entries = 0;
        while (pending.TryPop(out (string Path, bool Configured) item))
        {
            cancellationToken.ThrowIfCancellationRequested();
            (string path, bool configured) = item;
            try
            {
                var attributes = File.GetAttributes(path);
                if (!configured && (attributes & FileAttributes.ReparsePoint) != 0 || !seen.Add(path)) continue;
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
                        pending.Push((child, false));
                        if (++entries % 128 == 0)
                        {
                            if (cancellationToken.WaitHandle.WaitOne(1)) cancellationToken.ThrowIfCancellationRequested();
                        }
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
