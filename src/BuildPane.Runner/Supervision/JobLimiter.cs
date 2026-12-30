using BuildPane.Core.Abstractions;
using BuildPane.Core.Models;

namespace BuildPane.Runner.Supervision;

/// <summary>
/// Limits everything below the runner's listener when a job starts. The listener itself stays as it is, so that it keeps
/// answering GitHub. Not safe for concurrent use.
/// </summary>
public sealed class JobLimiter(IProcessSampler processes, IProcessLimiter limiter, ILogHub log)
{
    /// <summary>The listener reports a job a moment before its worker process exists, and the worker takes seconds to reach the first step.</summary>
    internal static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(500);

    /// <summary>The second time finds what a process started while the first one was going on.</summary>
    private const int Times = 2;

    private readonly Dictionary<Guid, int> done = [];
    private readonly HashSet<Guid> told = [];

    public async Task UpdateAsync(IReadOnlyList<RunnerState> runners, Func<CancellationToken, Task<BuildPaneConfig>> config, CancellationToken cancellationToken)
    {
        RunnerState[] active = [.. runners.Where(runner => runner is { CurrentJob.CompletedAt: null, ProcessId: not null })];
        foreach (Guid ended in done.Keys.Where(job => active.All(runner => runner.CurrentJob!.Id != job)).ToArray())
        {
            done.Remove(ended);
            told.Remove(ended);
            limiter.Release(ended);
        }
        RunnerState[] open = [.. active.Where(runner => done.GetValueOrDefault(runner.CurrentJob!.Id) < Times)];
        if (open.Length == 0) return;
        BuildPaneConfig settings = await config(cancellationToken);
        ProcessTree? tree = null;
        foreach (RunnerState runner in open)
        {
            Guid job = runner.CurrentJob!.Id;
            JobLimitSettings limits = JobLimitSettings.Effective(settings.Settings.Jobs, settings.Runners.FirstOrDefault(profile => profile.Id == runner.RunnerId)?.Jobs);
            // A change applies to the next job, as a priority cannot be raised again everywhere.
            if (!limits.HasPriority && !limits.HasCpuLimit) { done[job] = Times; continue; }
            tree ??= new(processes.Sample() ?? []);
            if (tree.Find(runner.ProcessId!.Value) is not { } listener) continue;
            ProcessUsage[] below = [.. tree.Below(listener).Skip(1).Select(item => item.Process)];
            if (below.Length == 0) continue;
            done[job] = done.GetValueOrDefault(job) + 1;
            string? problem;
            try { problem = await limiter.LimitAsync(job, below, limits, cancellationToken); }
            catch (Exception error) when (error is not OutOfMemoryException && !(error is OperationCanceledException && cancellationToken.IsCancellationRequested)) { problem = error.Message; }
            if (problem is not null && told.Add(job)) log.Publish(runner.RunnerId, LogSource.BuildPane, LogSeverity.Warning, "This job runs without all of its limits: " + problem);
        }
    }
}
