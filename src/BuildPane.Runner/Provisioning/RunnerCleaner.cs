using BuildPane.Core.Abstractions;
using BuildPane.Core.Models;

namespace BuildPane.Runner.Provisioning;

public sealed record CleanOptions(string? RunnerId = null, int OlderThanDays = 7, bool DiagOnly = false, bool DryRun = false);
public sealed record CleanItem(string RunnerId, string Path, string? Reason = null, long? Bytes = null, bool? Failed = null);
public sealed record CleanResult(bool DryRun, IReadOnlyList<CleanItem> Removed, IReadOnlyList<CleanItem> Skipped, long ReclaimedBytes, bool HasFailures);

public sealed class RunnerCleaner(IConfigStore config, ISupervisorLock locks, TimeProvider time, Func<RunnerProfile, bool>? running = null)
{
    private static readonly HashSet<string> Bookkeeping = new(StringComparer.OrdinalIgnoreCase) { "_tool", "_actions", "_temp", "_PipelineMapping" };

    public async Task<CleanResult> CleanAsync(CleanOptions options, CancellationToken cancellationToken = default)
    {
        if (options.OlderThanDays < 0) throw new BuildPaneException("--older-than must be zero or greater.");
        var configuration = await config.LoadAsync(cancellationToken);
        var profiles = configuration.Runners.Where(profile => options.RunnerId is null || profile.Id == options.RunnerId).ToArray();
        if (options.RunnerId is not null && profiles.Length == 0) throw new BuildPaneException("Unknown runner.");
        DateTimeOffset now = time.GetUtcNow();
        DateTimeOffset cutoff = options.OlderThanDays >= (now - DateTimeOffset.MinValue).Days ? DateTimeOffset.MinValue : now.AddDays(-options.OlderThanDays);
        var removed = new List<CleanItem>();
        var skipped = new List<CleanItem>();
        bool failed = false;
        foreach (RunnerProfile profile in profiles)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (running?.Invoke(profile) == true || running is null && RunnerActivity.IsRunning(profile))
            {
                skipped.Add(new(profile.Id, profile.InstallDirectory, "Runner is active outside BuildPane. Stop it and retry."));
                continue;
            }
            IDisposable? lease;
            try { lease = locks.TryAcquireRunner(profile); }
            catch (BuildPaneException e) { skipped.Add(new(profile.Id, profile.InstallDirectory, e.Message, Failed: true)); failed = true; continue; }
            using IDisposable? acquired = lease;
            if (lease is null)
            {
                skipped.Add(new(profile.Id, profile.InstallDirectory, "Runner is supervised or busy. Stop BuildPane supervision (buildpane stop) and retry."));
                continue;
            }
            if (!options.DiagOnly)
            {
                string? work = null;
                try { work = Path.GetFullPath(Path.Combine(profile.InstallDirectory, profile.WorkDirectory)); }
                catch (Exception e) when (e is ArgumentException or NotSupportedException) { skipped.Add(new(profile.Id, profile.WorkDirectory, e.Message, Failed: true)); failed = true; }
                if (work is not null)
                {
                if (UnsafeWork(profile, work) is { } reason)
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
                            if (!IsDirectory(entry) && !IsLink(entry)) continue;
                            Scan scan = Inspect(entry, cancellationToken);
                            if (scan.Error is not null) { skipped.Add(new(profile.Id, entry, scan.Error, Failed: true)); failed = true; continue; }
                            if (scan.Newest > cutoff) { skipped.Add(new(profile.Id, entry, "Newer than the age limit.")); continue; }
                            if (options.DryRun) { removed.Add(new(profile.Id, entry, Bytes: scan.Bytes)); continue; }
                            await RemoveAsync(profile.Id, entry, removed, skipped, cancellationToken);
                        }
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException)
                    { skipped.Add(new(profile.Id, work, e.Message, Failed: true)); failed = true; }
                }
                }
            }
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
                    if (path == worker || path == listener) { skipped.Add(new(profile.Id, path, "Current runner or worker log is preserved.")); continue; }
                    await CleanDiagnosticAsync(profile.Id, path, cutoff, options.DryRun, removed, skipped, cancellationToken);
                }
                string pages = Path.Combine(diag, "pages");
                if (Directory.Exists(pages) && !IsLink(pages))
                    foreach (string path in Directory.EnumerateFiles(pages, "*.log").Order(StringComparer.Ordinal))
                        await CleanDiagnosticAsync(profile.Id, path, cutoff, options.DryRun, removed, skipped, cancellationToken);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            { skipped.Add(new(profile.Id, diag, e.Message, Failed: true)); failed = true; }
        }
        long reclaimed = removed.Sum(item => item.Bytes ?? 0);
        return new(options.DryRun, removed, skipped, reclaimed, failed || skipped.Any(item => item.Failed == true));
    }

    private static string? UnsafeWork(RunnerProfile runner, string work)
    {
        if (IsLink(work)) return "Work folder is a link; it was not followed.";
        string? root = Path.GetPathRoot(work);
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (Same(work, root) || !string.IsNullOrWhiteSpace(home) && Same(work, home)) return "Refusing a drive root or home folder.";
        string install = Path.GetFullPath(runner.InstallDirectory);
        if (Same(work, install) || install.StartsWith(work + Path.DirectorySeparatorChar, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            return "Work folder contains the runner installation.";
        if (Directory.Exists(work) && (File.Exists(Path.Combine(work, ".runner")) || File.Exists(Path.Combine(work, "config.sh")) || File.Exists(Path.Combine(work, "run.sh")) || File.Exists(Path.Combine(work, "bin", "Runner.Listener")) || File.Exists(Path.Combine(work, "bin", "Runner.Listener.exe"))))
            return "Work folder contains runner files.";
        return null;
    }

    private static bool Same(string first, string? second) => second is not null && (OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal).Equals(Path.TrimEndingDirectorySeparator(first), Path.TrimEndingDirectorySeparator(second));

    private static bool IsLink(string path) { try { return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0; } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; } }
    private static bool IsDirectory(string path) { try { return (File.GetAttributes(path) & FileAttributes.Directory) != 0; } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; } }

    private static Scan Inspect(string path, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        DateTimeOffset newest = DateTimeOffset.MinValue;
        long bytes = 0;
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
                    bool hasChildren = false;
                    foreach (string child in Directory.EnumerateFileSystemEntries(entry)) { hasChildren = true; stack.Push(child); }
                    if (!hasChildren && written > newest) newest = written;
                }
                else { if (written > newest) newest = written; bytes += new FileInfo(entry).Length; }
            }
            return new(newest, bytes, null);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException) { return new(newest, bytes, "Could not inspect: " + e.Message); }
    }

    private static async Task CleanDiagnosticAsync(string runner, string path, DateTimeOffset cutoff, bool dryRun, List<CleanItem> removed, List<CleanItem> skipped, CancellationToken token)
    {
        Scan scan = Inspect(path, token);
        if (scan.Error is not null) { skipped.Add(new(runner, path, scan.Error, Failed: true)); return; }
        if (scan.Newest > cutoff) { skipped.Add(new(runner, path, "Newer than the age limit.")); return; }
        if (dryRun) { removed.Add(new(runner, path, Bytes: scan.Bytes)); return; }
        await RemoveAsync(runner, path, removed, skipped, token);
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

    private sealed record Scan(DateTimeOffset Newest, long Bytes, string? Error);
}
