using BuildPane.Core.Abstractions;
using BuildPane.Core.Models;
using BuildPane.Runner.Provisioning;

namespace BuildPane.Runner.Supervision;

/// <summary>
/// Cleans the work folders of idle runners when disk space is low, with the checks of <c>buildpane clean</c>. Each runner takes no
/// jobs while its folder is cleaned, one runner at a time. Not thread-safe, except for its own background work.
/// </summary>
public sealed class AutoCleanup(IRunnerFleet fleet, IConfigStore config, ISupervisorLock locks, ILogHub log, TimeProvider time,
    Func<string, long?>? freeBytes = null, Func<RunnerProfile, bool>? running = null)
{
    /// <summary>How long a runner is left alone after its folder was looked at.</summary>
    internal static readonly TimeSpan Interval = TimeSpan.FromHours(1);

    /// <summary>How long a runner is left alone after it got a job, or did not stop, just before the cleaning.</summary>
    internal static readonly TimeSpan Retry = TimeSpan.FromMinutes(1);

    /// <summary>How long a runner is left alone after nothing that looked removable could be removed.</summary>
    internal static readonly TimeSpan Useless = TimeSpan.FromHours(6);

    // A checkout can have thousands of files that belong to someone else.
    private const int MaxLines = 5;

    // Removing a little more keeps space that hovers around the limit from starting this all the time.
    private const double Extra = 1.1;
    private static readonly RunnerHold Hold = new("Cleaning its work folder, because disk space is low.");
    private readonly RunnerCleaner cleaner = new(config, locks, time, running);
    private readonly Func<string, long?> freeBytes = freeBytes ?? Free;
    private readonly Dictionary<string, DateTimeOffset> next = new(StringComparer.Ordinal);
    private readonly HashSet<string> waiting = new(StringComparer.Ordinal);
    private DateTimeOffset? cleaned;
    private DateTimeOffset? warned;
    private Task work = Task.CompletedTask;

    /// <summary>Starts a cleaning if one is due. Never waits for it.</summary>
    public void Check(HostMetricsSnapshot? host, BuildPaneConfig current, Action<CleanupResult> completed, CancellationToken cancellationToken)
    {
        CleanupSettings settings = current.Settings.Cleanup;
        long limit = settings.BelowGigabytes * 1024L * 1024L * 1024L;
        if (limit == 0 || host is null || !work.IsCompleted) return;
        string[] low = [.. host.Disks.Where(disk => disk.FreeBytes < limit).Select(disk => disk.Path)];
        DateTimeOffset now = time.GetUtcNow();
        RunnerProfile[] due = [.. current.Runners.Where(runner => low.Contains(Work(runner), StringComparer.Ordinal) && now >= next.GetValueOrDefault(runner.Id))];
        // A runner is usually busy when its disk fills up. Its turn comes once the job has ended.
        HashSet<string> idle = [.. fleet.States.Where(state => state.CurrentJob is not { CompletedAt: null } && state.Status is RunnerStatus.Listening or RunnerStatus.Paused).Select(state => state.RunnerId)];
        foreach (RunnerProfile runner in due.Where(runner => !idle.Contains(runner.Id) && waiting.Add(runner.Id)))
            log.Publish(runner.Id, LogSource.BuildPane, LogSeverity.Info, "Disk space is low. The work folder is cleaned when the runner is idle.");
        RunnerProfile[] runners = [.. due.Where(runner => idle.Contains(runner.Id))];
        if (runners.Length == 0) return;
        work = Task.Run(() => RunAsync(runners, settings, (long)(limit * Extra), completed, cancellationToken), CancellationToken.None);
    }

    /// <summary>Completes when no cleaning runs.</summary>
    public Task Completion => work;

    private async Task RunAsync(RunnerProfile[] runners, CleanupSettings settings, long enough, Action<CleanupResult> completed, CancellationToken token)
    {
        long bytes = 0;
        int count = 0;
        bool looked = false;
        try
        {
            foreach (RunnerProfile runner in runners)
            {
                bool Enough() => freeBytes(Work(runner)) >= enough;
                if (Enough()) continue;
                next[runner.Id] = time.GetUtcNow() + Interval;
                waiting.Remove(runner.Id);
                // Stopping a runner can lose a job that GitHub is just handing out, so only stop it when that gains something.
                CleanResult preview = await cleaner.CleanAsync(new(runner.Id, settings.OlderThanDays, DryRun: true) { WhileSupervised = true }, token);
                if (preview.Removed.Count == 0)
                {
                    looked = true;
                    Report(runner, preview);
                    continue;
                }
                CleanResult? result = null;
                if (!await fleet.RunWhileIdleAsync(runner.Id, Hold, async () =>
                    result = await cleaner.CleanAsync(new(runner.Id, settings.OlderThanDays) { Enough = Enough }, token), token))
                {
                    next[runner.Id] = time.GetUtcNow() + Retry;
                    continue;
                }
                looked = true;
                Report(runner, result!);
                if (result!.Removed.Count == 0 && result.HasFailures) next[runner.Id] = time.GetUtcNow() + Useless;
                bytes += result.ReclaimedBytes;
                count += result.Removed.Count;
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
        catch (Exception error) when (error is not OutOfMemoryException) { log.Publish(null, LogSource.BuildPane, LogSeverity.Error, "Automatic cleanup failed: " + error.Message); }
        if (!looked) return;
        DateTimeOffset now = time.GetUtcNow();
        if (count > 0) cleaned = now;
        else
        {
            // Another runner's cleaning says more, and once is enough for all of them.
            if (now - cleaned < Interval || now - warned < Interval) return;
            warned = now;
            log.Publish(null, LogSource.BuildPane, LogSeverity.Warning, "Disk space is low, and automatic cleanup found nothing to remove.");
        }
        completed(new(now, count, bytes));
    }

    private void Report(RunnerProfile runner, CleanResult result)
    {
        Lines(result.Removed, LogSeverity.Info, item => $"Disk space is low: removed {item.Path} ({Size(item.Bytes ?? 0)}).", "removed");
        Lines([.. result.Skipped.Where(item => item.Failed == true)], LogSeverity.Warning, item => $"Not cleaned: {item.Path}: {item.Reason}", "not cleaned");

        void Lines(IReadOnlyList<CleanItem> items, LogSeverity severity, Func<CleanItem, string> text, string what)
        {
            foreach (CleanItem item in items.Take(MaxLines)) log.Publish(runner.Id, LogSource.BuildPane, severity, text(item));
            if (items.Count > MaxLines) log.Publish(runner.Id, LogSource.BuildPane, severity, FormattableString.Invariant($"{items.Count - MaxLines} more were {what}."));
        }
    }

    private static string Work(RunnerProfile runner) => Path.Combine(runner.InstallDirectory, runner.WorkDirectory);

    private static string Size(long bytes) => FormattableString.Invariant($"{bytes / 1_073_741_824d:0.0} GiB");

    private static long? Free(string path)
    {
        try
        {
            var directory = new DirectoryInfo(Path.GetFullPath(path));
            while (directory is { Exists: false }) directory = directory.Parent;
            return directory is null ? null : new DriveInfo(directory.FullName).AvailableFreeSpace;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException) { return null; }
    }
}
