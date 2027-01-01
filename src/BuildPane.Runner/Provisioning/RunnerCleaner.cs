using BuildPane.Core.Abstractions;
using BuildPane.Core.Models;

namespace BuildPane.Runner.Provisioning;

public sealed record CleanOptions(string? RunnerId = null, int OlderThanDays = 7, bool DiagOnly = false, bool DryRun = false)
{
    /// <summary>Asked before each removal; nothing more is removed once it says true.</summary>
    public Func<bool>? Enough { get; init; }

    /// <summary>With <see cref="DryRun"/>: look at a runner that is in service. The answer can be out of date right away.</summary>
    public bool WhileSupervised { get; init; }
}

public sealed record CleanItem(string RunnerId, string Path, string? Reason = null, long? Bytes = null, bool? Failed = null);
public sealed record CleanResult(bool DryRun, IReadOnlyList<CleanItem> Removed, IReadOnlyList<CleanItem> Skipped, long ReclaimedBytes, bool HasFailures);

public sealed class RunnerCleaner(IConfigStore config, ISupervisorLock locks, TimeProvider time, Func<RunnerProfile, bool>? running = null, IRunnerBridge? bridge = null)
{
    private static readonly HashSet<string> Bookkeeping = new(StringComparer.OrdinalIgnoreCase) { "_tool", "_actions", "_temp", "_PipelineMapping" };

    public async Task<CleanResult> CleanAsync(CleanOptions options, CancellationToken cancellationToken = default)
    {
        if (options.OlderThanDays < 0) throw new BuildPaneException("--older-than must be zero or greater.") { Code = ErrorCodes.InvalidArgument };
        var configuration = await config.LoadAsync(cancellationToken);
        var profiles = configuration.Runners.Where(profile => options.RunnerId is null || profile.Id == options.RunnerId).ToArray();
        if (options.RunnerId is not null && profiles.Length == 0) throw new BuildPaneException("Unknown runner.") { Code = ErrorCodes.NotFound };
        bool look = options is { DryRun: true, WhileSupervised: true };
        bool Active(RunnerProfile profile, List<CleanItem> skipped) => !look && IsActive(profile, skipped);
        DateTimeOffset now = time.GetUtcNow();
        DateTimeOffset cutoff = options.OlderThanDays >= (now - DateTimeOffset.MinValue).Days ? DateTimeOffset.MinValue : now.AddDays(-options.OlderThanDays);
        var removed = new List<CleanItem>();
        var skipped = new List<CleanItem>();
        bool failed = false;
        await using IDashboardSource? dashboard = await DashboardAsync(cancellationToken);
        foreach (RunnerProfile profile in profiles)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Active(profile, skipped)) continue;
            IDisposable? cleaning;
            try { cleaning = look ? null : locks.TryAcquireCleaning(profile); }
            catch (BuildPaneException e) { skipped.Add(new(profile.Id, profile.InstallDirectory, e.Message, Failed: true)); failed = true; continue; }
            using IDisposable? cleaningLease = cleaning;
            if (cleaning is null && !look)
            {
                skipped.Add(new(profile.Id, profile.InstallDirectory, "Runner cleanup is already in progress; retry when it finishes."));
                continue;
            }
            RunnerState? state = dashboard?.Current.Runners.FirstOrDefault(runner => runner.RunnerId == profile.Id);
            if (state is not null && state.Status != RunnerStatus.Paused)
            {
                string reason = state.Status switch
                {
                    RunnerStatus.Draining => "Runner is draining an active job; wait until it is paused and retry.",
                    RunnerStatus.Busy => "Runner is busy; wait until it is paused and retry.",
                    RunnerStatus.Listening => "Runner is idle but supervised; pause it and wait until it is paused, then retry.",
                    _ => $"Runner is supervised ({state.Status}); pause it and wait until it is paused, then retry.",
                };
                skipped.Add(new(profile.Id, profile.InstallDirectory, reason));
                continue;
            }
            IDisposable? lease;
            try { lease = look ? null : locks.TryAcquireRunner(profile); }
            catch (BuildPaneException e) { skipped.Add(new(profile.Id, profile.InstallDirectory, e.Message, Failed: true)); failed = true; continue; }
            using IDisposable? acquired = lease;
            if (lease is null && !look)
            {
                skipped.Add(new(profile.Id, profile.InstallDirectory, "Runner is supervised or busy. Stop BuildPane supervision (buildpane stop) and retry."));
                continue;
            }
            if (Active(profile, skipped)) continue;
            bool stopped = false;
            if (!options.DiagOnly)
            {
                string? work = null;
                try { work = Path.GetFullPath(Path.Combine(profile.InstallDirectory, profile.WorkDirectory)); }
                catch (Exception e) when (e is ArgumentException or NotSupportedException or IOException or UnauthorizedAccessException) { skipped.Add(new(profile.Id, profile.WorkDirectory, e.Message, Failed: true)); failed = true; }
                if (work is not null)
                {
                string? reason = null;
                try { reason = UnsafeWork(configuration.Runners, profile, work); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException) { reason = "Could not verify work folder: " + e.Message; }
                if (reason is not null)
                {
                    skipped.Add(new(profile.Id, work, reason, Failed: true)); failed = true;
                }
                else if (!Directory.Exists(work))
                {
                    skipped.Add(new(profile.Id, work, "Work folder is missing."));
                }
                else
                {
                    try
                    {
                        foreach (string entry in Directory.EnumerateFileSystemEntries(work).Order(StringComparer.Ordinal))
                        {
                            string name = Path.GetFileName(entry);
                            if (Bookkeeping.Contains(name)) continue;
                            if (Active(profile, skipped)) { stopped = true; break; }
                            if (!IsDirectory(entry) && !IsLink(entry))
                            {
                                skipped.Add(new(profile.Id, entry, "Loose work-folder files are preserved."));
                                continue;
                            }
                            Scan scan = Inspect(entry, cancellationToken);
                            if (scan.Error is not null) { skipped.Add(new(profile.Id, entry, scan.Error, Failed: true)); failed = true; continue; }
                            if (scan.RunnerFiles) { skipped.Add(new(profile.Id, entry, "Contains runner files; it was not cleaned.", Failed: true)); failed = true; continue; }
                            if (scan.Newest > cutoff) { skipped.Add(new(profile.Id, entry, "Newer than the age limit.")); continue; }
                            if (options.DryRun) { removed.Add(new(profile.Id, entry, Bytes: scan.Bytes)); continue; }
                            if (options.Enough?.Invoke() == true || Active(profile, skipped)) { stopped = true; break; }
                            await RemoveAsync(profile.Id, entry, removed, skipped, cancellationToken);
                        }
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException)
                    { skipped.Add(new(profile.Id, work, e.Message, Failed: true)); failed = true; }
                }
                }
            }
            if (stopped) continue;
            string diag = Path.Combine(profile.InstallDirectory, "_diag");
            if (!Directory.Exists(diag)) { if (options.DiagOnly) skipped.Add(new(profile.Id, diag, "Diagnostics folder is missing.")); continue; }
            if (IsLink(diag)) { skipped.Add(new(profile.Id, diag, "Diagnostics folder is a link; it was not followed.", Failed: true)); failed = true; continue; }
            try
            {
                string[] files = Directory.EnumerateFiles(diag, "*.log", SearchOption.TopDirectoryOnly).Order(StringComparer.Ordinal).ToArray();
                string? worker = files.Where(path => Path.GetFileName(path).StartsWith("Worker_", StringComparison.OrdinalIgnoreCase)).OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault();
                string? listener = files.Where(path => Path.GetFileName(path).StartsWith("Runner_", StringComparison.OrdinalIgnoreCase)).OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault();
                foreach (string path in files)
                {
                    if (Active(profile, skipped)) { stopped = true; break; }
                    if (path == worker || path == listener) { skipped.Add(new(profile.Id, path, "Current runner or worker log is preserved.")); continue; }
                    if (await CleanDiagnosticAsync(profile.Id, path, cutoff, options.DryRun, removed, skipped, () => options.Enough?.Invoke() == true || Active(profile, skipped), cancellationToken))
                    { stopped = true; break; }
                }
                if (stopped) continue;
                string pages = Path.Combine(diag, "pages");
                if (Directory.Exists(pages) && !IsLink(pages))
                    foreach (string path in Directory.EnumerateFiles(pages, "*.log").Order(StringComparer.Ordinal))
                    {
                        if (Active(profile, skipped)) { stopped = true; break; }
                        if (await CleanDiagnosticAsync(profile.Id, path, cutoff, options.DryRun, removed, skipped, () => options.Enough?.Invoke() == true || Active(profile, skipped), cancellationToken))
                        { stopped = true; break; }
                    }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            { skipped.Add(new(profile.Id, diag, e.Message, Failed: true)); failed = true; }
        }
        long reclaimed = removed.Sum(item => item.Bytes ?? 0);
        return new(options.DryRun, removed, skipped, reclaimed, failed || skipped.Any(item => item.Failed == true));
    }

    private async Task<IDashboardSource?> DashboardAsync(CancellationToken token)
    {
        if (bridge is null) return null;
        var connection = await bridge.ConnectAsync(TimeSpan.FromSeconds(1), token);
        return connection.Status == BridgeConnectStatus.Connected ? connection.Source : null;
    }

    private bool IsActive(RunnerProfile profile, List<CleanItem> skipped)
    {
        bool active;
        try { active = running?.Invoke(profile) == true || running is null && RunnerActivity.IsRunning(profile); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            skipped.Add(new(profile.Id, profile.InstallDirectory, "Could not determine runner activity: " + e.Message, Failed: true));
            return true;
        }
        if (active) skipped.Add(new(profile.Id, profile.InstallDirectory, "Runner is active outside BuildPane. Stop it and retry."));
        return active;
    }

    private static string? UnsafeWork(IReadOnlyList<RunnerProfile> runners, RunnerProfile runner, string work)
    {
        if (IsLink(work)) return "Work folder is a link; it was not followed.";
        string resolved = RunnerPaths.Resolve(work);
        string? root = Path.GetPathRoot(resolved);
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (root is not null && RunnerPaths.Same(resolved, root) || !string.IsNullOrWhiteSpace(home) && RunnerPaths.Same(resolved, RunnerPaths.Resolve(home))) return "Refusing a drive root or home folder.";
        string install = RunnerPaths.Resolve(runner.InstallDirectory);
        if (RunnerPaths.Contains(resolved, install))
            return "Work folder contains the runner installation.";
        foreach (string reserved in new[] { "bin", "externals", "_diag" })
            if (RunnerPaths.Contains(RunnerPaths.Resolve(Path.Combine(runner.InstallDirectory, reserved)), resolved))
                return "Work folder is a reserved runner directory.";
        foreach (RunnerProfile other in runners)
        {
            if (other.Id == runner.Id) continue;
            string otherInstall = RunnerPaths.Resolve(other.InstallDirectory);
            string otherWork = RunnerPaths.Resolve(Path.Combine(other.InstallDirectory, other.WorkDirectory));
            if (RunnerPaths.Contains(resolved, otherInstall) || RunnerPaths.Contains(otherInstall, resolved))
                return $"Work folder overlaps runner '{other.Id}' installation.";
            if (RunnerPaths.Contains(resolved, otherWork) || RunnerPaths.Contains(otherWork, resolved))
                return $"Work folder overlaps runner '{other.Id}' work folder.";
        }
        if (Directory.Exists(work) && HasRunnerFiles(work))
            return "Work folder contains runner files.";
        return null;
    }

    private static bool HasRunnerFiles(string path) =>
        File.Exists(Path.Combine(path, ".runner")) || File.Exists(Path.Combine(path, "config.sh")) && File.Exists(Path.Combine(path, "run.sh")) ||
        File.Exists(Path.Combine(path, "bin", "Runner.Listener")) || File.Exists(Path.Combine(path, "bin", "Runner.Listener.exe")) ||
        File.Exists(Path.Combine(path, "bin", "Runner.Worker")) || File.Exists(Path.Combine(path, "bin", "Runner.Worker.exe"));

    private static bool IsLink(string path) { try { return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0; } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; } }
    private static bool IsDirectory(string path) { try { return (File.GetAttributes(path) & FileAttributes.Directory) != 0; } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; } }

    private static Scan Inspect(string path, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        DateTimeOffset newest = DateTimeOffset.MinValue;
        long bytes = 0;
        bool runnerFiles = false;
        var stack = new Stack<string>();
        stack.Push(path);
        try
        {
            while (stack.TryPop(out string? entry))
            {
                token.ThrowIfCancellationRequested();
                var attributes = File.GetAttributes(entry);
                DateTimeOffset written = File.GetLastWriteTimeUtc(entry);
                if ((attributes & FileAttributes.ReparsePoint) != 0) { if (written > newest) newest = written; continue; }
                if ((attributes & FileAttributes.Directory) != 0)
                {
                    if (HasRunnerFiles(entry)) runnerFiles = true;
                    if (entry == path && written > newest) newest = written;
                    foreach (string child in Directory.EnumerateFileSystemEntries(entry)) stack.Push(child);
                }
                else { if (written > newest) newest = written; bytes += new FileInfo(entry).Length; }
            }
            return new(newest, bytes, null, runnerFiles);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException) { return new(newest, bytes, "Could not inspect: " + e.Message); }
    }

    private static async Task<bool> CleanDiagnosticAsync(string runner, string path, DateTimeOffset cutoff, bool dryRun, List<CleanItem> removed, List<CleanItem> skipped, Func<bool> active, CancellationToken token)
    {
        Scan scan = Inspect(path, token);
        if (scan.Error is not null) { skipped.Add(new(runner, path, scan.Error, Failed: true)); return false; }
        if (scan.Newest > cutoff) { skipped.Add(new(runner, path, "Newer than the age limit.")); return false; }
        if (dryRun) { removed.Add(new(runner, path, Bytes: scan.Bytes)); return false; }
        if (active()) return true;
        await RemoveAsync(runner, path, removed, skipped, token);
        return false;
    }

    private static async Task RemoveAsync(string runner, string path, List<CleanItem> removed, List<CleanItem> skipped, CancellationToken token)
    {
        if (!IsDirectory(path) || IsLink(path))
        {
            Scan scan = Inspect(path, token);
            if (scan.Error is not null) { skipped.Add(new(runner, path, scan.Error, Failed: true)); return; }
            try { await RunnerManager.DeleteEntryAsync(path, token); removed.Add(new(runner, path, Bytes: scan.Bytes)); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException) { skipped.Add(new(runner, path, "Could not remove: " + e.Message, Failed: true)); }
            return;
        }
        Scan root = Inspect(path, token);
        if (root.Error is not null) { skipped.Add(new(runner, path, root.Error, Failed: true)); return; }
        var children = new List<CleanItem>();
        var failures = new List<CleanItem>();
        try
        {
            foreach (string child in Directory.EnumerateFileSystemEntries(path).Order(StringComparer.Ordinal))
                await RemoveAsync(runner, child, children, failures, token);
            if (failures.Count == 0)
            {
                await RunnerManager.DeleteEmptyDirectoryAsync(path, token);
                removed.Add(new(runner, path, Bytes: root.Bytes));
                return;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        { failures.Add(new(runner, path, "Could not remove: " + e.Message, Failed: true)); }
        removed.AddRange(children);
        skipped.AddRange(failures);
    }

    private sealed record Scan(DateTimeOffset Newest, long Bytes, string? Error, bool RunnerFiles = false);
}
