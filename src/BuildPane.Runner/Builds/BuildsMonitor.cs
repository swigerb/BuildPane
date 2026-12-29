using System.Collections.Concurrent;
using BuildPane.Core.Abstractions;
using BuildPane.Core.Models;

namespace BuildPane.Runner.Builds;

/// <summary>
/// Keeps a <see cref="BuildsSnapshot"/> up to date while a dashboard is open. It asks more often while something is
/// active, less often with many repositories, and stops before an account's rate limit is used up.
/// </summary>
public sealed class BuildsMonitor(IBuildsClient client, Func<CancellationToken, Task<BuildTargets>> loadTargets, TimeProvider time)
{
    internal static readonly TimeSpan ActiveInterval = TimeSpan.FromSeconds(15);
    internal static readonly TimeSpan IdleInterval = TimeSpan.FromMinutes(1);
    internal static readonly TimeSpan JobsInterval = TimeSpan.FromSeconds(10);

    /// <summary>How often to look for active runs that are older than the newest ones.</summary>
    internal static readonly TimeSpan OlderActiveInterval = TimeSpan.FromMinutes(1);
    private static readonly int OlderActiveRequests = GitHubBuildsClient.ActiveStatuses.Length;

    /// <summary>How often to look for jobs that wait for a runner, and in how many runs at most.</summary>
    internal static readonly TimeSpan QueueInterval = TimeSpan.FromMinutes(1);
    internal const int MaxQueueRuns = 10;
    private const int ConcurrentRequests = 4;

    /// <summary>Leaves most of the hourly limit to everything else that uses the account.</summary>
    private const double BudgetShare = 0.25;
    private const double ReserveShare = 0.1;

    private readonly object gate = new();
    private readonly Dictionary<GitHubRepository, IReadOnlyList<WorkflowRun>> known = [];
    private readonly ConcurrentDictionary<GitHubRepository, (DateTimeOffset At, IReadOnlyList<WorkflowRun> Runs)> olderActive = [];
    private readonly Dictionary<string, int> queueRequests = [];
    private DateTimeOffset queueDue = DateTimeOffset.MinValue;
    private BuildsSnapshot current = BuildsSnapshot.Empty;
    private BuildTargets targets = new([], []);
    private (GitHubRepository Repository, long Id)? opened;
    private bool openedChanged;
    private bool refresh;
    private TaskCompletionSource wake = NewSignal();

    public BuildsSnapshot Current => Volatile.Read(ref current);

    /// <summary>Loads and follows the jobs of a run; null stops following.</summary>
    public void Open(WorkflowRun? run)
    {
        lock (gate)
        {
            (GitHubRepository, long)? next = run is null ? null : (run.Repository, run.Id);
            if (opened == next) return;
            opened = next;
            openedChanged = true;
            wake.TrySetResult();
        }
    }

    /// <summary>Asks GitHub again now, for example after a rerun or a cancel.</summary>
    public void Refresh()
    {
        lock (gate) { refresh = true; wake.TrySetResult(); }
    }

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        DateTimeOffset runsDue = DateTimeOffset.MinValue;
        DateTimeOffset jobsDue = DateTimeOffset.MaxValue;
        while (true)
        {
            Task signal;
            (GitHubRepository Repository, long Id)? open;
            lock (gate)
            {
                if (wake.Task.IsCompleted) wake = NewSignal();
                signal = wake.Task;
                open = opened;
                if (refresh) { runsDue = DateTimeOffset.MinValue; olderActive.Clear(); queueDue = DateTimeOffset.MinValue; if (open is not null) jobsDue = DateTimeOffset.MinValue; }
                if (openedChanged) jobsDue = open is null ? DateTimeOffset.MaxValue : DateTimeOffset.MinValue;
                refresh = openedChanged = false;
            }

            if (time.GetUtcNow() >= runsDue)
            {
                WorkflowRun? before = Find(open);
                await PollRunsAsync(open, cancellationToken);
                if (time.GetUtcNow() >= queueDue)
                {
                    await PollQueueAsync(cancellationToken);
                    queueDue = time.GetUtcNow() + QueueInterval;
                }
                runsDue = time.GetUtcNow() + Interval();
                // A finished run is not followed any more, so fetch its jobs again when it changed.
                if (open is not null && Find(open) is { } after && before is not null && (after.State != before.State || after.Attempt != before.Attempt)) jobsDue = DateTimeOffset.MinValue;
            }
            if (open is { } run && time.GetUtcNow() >= jobsDue)
            {
                bool follow = await PollJobsAsync(run.Repository, run.Id, cancellationToken);
                jobsDue = follow ? time.GetUtcNow() + JobsInterval : DateTimeOffset.MaxValue;
            }

            TimeSpan wait = (runsDue < jobsDue ? runsDue : jobsDue) - time.GetUtcNow();
            if (wait <= TimeSpan.Zero) continue;
            using var delay = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            await Task.WhenAny(Task.Delay(wait, time, delay.Token), signal);
            await delay.CancelAsync();
            cancellationToken.ThrowIfCancellationRequested();
        }
    }

    /// <summary>One round for a single command, such as <c>buildpane builds</c>.</summary>
    public async Task<BuildsSnapshot> FetchAsync(CancellationToken cancellationToken = default)
    {
        await PollRunsAsync(null, cancellationToken);
        return Current;
    }

    /// <summary>One round that also looks for jobs waiting for a runner; see <see cref="QueueAlerts"/>.</summary>
    public async Task<BuildsSnapshot> FetchQueueAsync(CancellationToken cancellationToken = default)
    {
        await PollRunsAsync(null, cancellationToken);
        await PollQueueAsync(cancellationToken);
        return Current;
    }

    /// <summary>Alerts about jobs that wait for a runner, given what the runners here are doing now.</summary>
    public IReadOnlyList<JobAlert> QueueAlerts(IReadOnlyList<RunnerState> runners)
    {
        BuildsSnapshot snapshot = Current;
        if (snapshot.QueuedJobs.Count == 0) return [];
        HashSet<(GitHubRepository, long)> active = snapshot.Runs.Where(run => run.IsActive).Select(run => (run.Repository, run.Id)).ToHashSet();
        return QueueWatch.Check(snapshot.QueuedJobs.Where(job => active.Contains((job.Repository, job.RunId))), Volatile.Read(ref targets), runners, time.GetUtcNow());
    }

    private async Task PollQueueAsync(CancellationToken cancellationToken)
    {
        int patience = targets.Alerts.WaitingMinutes;
        DateTimeOffset before = time.GetUtcNow() - TimeSpan.FromMinutes(patience);
        // Later jobs of a running run can wait for a runner too. A run that is younger cannot have a job that waits too long.
        WorkflowRun[] runs = patience <= 0 ? [] : Current.Runs.Where(run => run.State is BuildState.Queued or BuildState.Running && run.CreatedAt <= before)
            .OrderBy(run => run.State == BuildState.Queued ? 0 : 1).ThenBy(run => run.CreatedAt).Take(MaxQueueRuns).ToArray();
        queueRequests.Clear();
        foreach (IGrouping<string, WorkflowRun> host in runs.GroupBy(run => run.Repository.Host)) queueRequests[host.Key] = host.Count();
        var found = new IReadOnlyList<WorkflowJob>[runs.Length];
        var errors = new BuildsError?[runs.Length];
        await Parallel.ForEachAsync(Enumerable.Range(0, runs.Length), new ParallelOptions { MaxDegreeOfParallelism = ConcurrentRequests, CancellationToken = cancellationToken },
            async (index, token) =>
            {
                found[index] = [];
                // No answer means no alert.
                if (Reserve(runs[index].Repository) is { } reserved) { errors[index] = reserved; return; }
                try { found[index] = (await client.GetJobsAsync(runs[index].Repository, runs[index].Id, token)).Where(job => job.State == BuildState.Queued).ToArray(); }
                catch (BuildsException error) { errors[index] = error.Error; }
                catch (Exception error) when (error is not OutOfMemoryException && !token.IsCancellationRequested) { errors[index] = new(BuildsErrorKind.Other, error.Message, runs[index].Repository); }
            });
        Update(snapshot => snapshot with { QueuedJobs = found.SelectMany(jobs => jobs).ToArray(), QueueError = errors.OfType<BuildsError>().FirstOrDefault() });
    }

    /// <summary>One bad round is shown and must not end the monitor.</summary>
    private async Task PollRunsAsync((GitHubRepository Repository, long Id)? open, CancellationToken cancellationToken)
    {
        try { await PollRepositoriesAsync(open, cancellationToken); }
        catch (Exception error) when (error is not OutOfMemoryException && !cancellationToken.IsCancellationRequested)
        {
            Update(snapshot => snapshot with { Loaded = true, Errors = [new(BuildsErrorKind.Other, error.Message)] });
        }
    }

    private async Task PollRepositoriesAsync((GitHubRepository Repository, long Id)? open, CancellationToken cancellationToken)
    {
        Volatile.Write(ref targets, await loadTargets(cancellationToken));
        IReadOnlyList<GitHubRepository> repositories = targets.Repositories;
        var errors = new BuildsError?[repositories.Count];
        var results = new IReadOnlyList<WorkflowRun>?[repositories.Count];
        await Parallel.ForEachAsync(Enumerable.Range(0, repositories.Count),
            new ParallelOptions { MaxDegreeOfParallelism = ConcurrentRequests, CancellationToken = cancellationToken }, async (index, token) =>
            {
                GitHubRepository repository = repositories[index];
                if (Reserve(repository) is { } reserved) { errors[index] = reserved; return; }
                try { results[index] = await GetRunsAsync(repository, open, token); }
                catch (BuildsException error) { errors[index] = error.Error; }
            });

        bool answered = false;
        for (int index = 0; index < repositories.Count; index++)
        {
            if (results[index] is { } runs) { known[repositories[index]] = runs; answered = true; }
            // Keep showing the last known runs through an outage, but not those of a repository that is out of reach.
            else if (errors[index]?.Kind == BuildsErrorKind.NoAccess) known.Remove(repositories[index]);
        }
        for (int index = 0; index < repositories.Count; index++)
            if (errors[index]?.Kind == BuildsErrorKind.NoAccess && targets.FromHistory.Contains(repositories[index])) errors[index] = null;
        BuildsError[] found = errors.OfType<BuildsError>().ToArray();
        if (targets.Problem is { } missing) found = [.. found, new(BuildsErrorKind.Other, missing)];
        foreach (GitHubRepository removed in known.Keys.Except(repositories).ToArray()) known.Remove(removed);
        WorkflowRun[] ordered = known.Values.SelectMany(runs => runs).OrderByDescending(run => run.IsActive).ThenByDescending(run => run.CreatedAt).ThenByDescending(run => run.Id).ToArray();
        Update(snapshot => snapshot with
        {
            Loaded = true, RepositoryCount = repositories.Count, Repositories = repositories, Runs = ordered, Errors = found,
            UpdatedAt = answered ? time.GetUtcNow() : snapshot.UpdatedAt,
        });
    }

    private async Task<IReadOnlyList<WorkflowRun>> GetRunsAsync(GitHubRepository repository, (GitHubRepository Repository, long Id)? open, CancellationToken cancellationToken)
    {
        IReadOnlyList<WorkflowRun> newest = await client.GetRunsAsync(repository, cancellationToken);
        var runs = newest.ToDictionary(run => run.Id);
        if (newest.Count >= IBuildsClient.NewestRuns)
        {
            DateTimeOffset now = time.GetUtcNow();
            if (!olderActive.TryGetValue(repository, out var older) || now - older.At >= OlderActiveInterval)
                olderActive[repository] = older = (now, await client.GetActiveRunsAsync(repository, cancellationToken));
            foreach (WorkflowRun run in older.Runs) runs.TryAdd(run.Id, run);
        }
        else olderActive.TryRemove(repository, out _);
        // The opened run can be older than all of these, and the user is looking at it.
        if (open is { } opened && opened.Repository.Equals(repository) && !newest.Any(run => run.Id == opened.Id))
        {
            try { runs[opened.Id] = await client.GetRunAsync(repository, opened.Id, cancellationToken); }
            // A deleted run says nothing about access to the repository.
            catch (BuildsException error) when (error.Error.Kind == BuildsErrorKind.NoAccess) { runs.Remove(opened.Id); }
        }
        return runs.Values.ToArray();
    }

    /// <returns>Whether the run is still going and its jobs should be fetched again.</returns>
    private async Task<bool> PollJobsAsync(GitHubRepository repository, long runId, CancellationToken cancellationToken)
    {
        BuildsError? problem = Reserve(repository);
        IReadOnlyList<WorkflowJob>? jobs = null;
        if (problem is null)
        {
            try { jobs = (await client.GetJobsAsync(repository, runId, cancellationToken)).Select(targets.Classify).ToArray(); }
            catch (BuildsException error) { problem = error.Error; }
            catch (Exception error) when (error is not OutOfMemoryException && !cancellationToken.IsCancellationRequested) { problem = new(BuildsErrorKind.Other, error.Message, repository); }
        }
        Update(snapshot => jobs is not null ? snapshot with { JobsRunId = runId, Jobs = jobs, JobsError = null }
            : snapshot with { JobsRunId = runId, Jobs = snapshot.JobsRunId == runId ? snapshot.Jobs : [], JobsError = problem });
        // A run that is gone or out of reach will not come back by asking again.
        if (problem is not null) return problem.Kind != BuildsErrorKind.NoAccess;
        return Find((repository, runId)) is { IsActive: true } || jobs!.Any(job => job.State is BuildState.Queued or BuildState.Waiting or BuildState.Running);
    }

    private BuildsError? Reserve(GitHubRepository repository)
    {
        if (client.RetryAt(repository.Host) is { } retry && retry > time.GetUtcNow())
            return new(BuildsErrorKind.RateLimited, "GitHub asked for a pause between requests.", repository, retry);
        if (client.RateLimit(repository.Host) is not { } limit || limit.ResetsAt <= time.GetUtcNow() || limit.Remaining > limit.Limit * ReserveShare) return null;
        return new(BuildsErrorKind.RateLimited, "Paused so that GitHub's request limit is not used up.", repository, limit.ResetsAt);
    }

    internal TimeSpan Interval()
    {
        BuildsSnapshot snapshot = Current;
        TimeSpan interval = !snapshot.Errors.Any(error => error.Kind is not (BuildsErrorKind.NoAccess or BuildsErrorKind.Other)) && snapshot.Runs.Any(run => run.IsActive) ? ActiveInterval : IdleInterval;
        foreach (IGrouping<string, GitHubRepository> host in targets.Repositories.GroupBy(repository => repository.Host))
        {
            double perHour = (client.RateLimit(host.Key)?.Limit ?? 5000) * BudgetShare;
            int count = host.Count();
            // Both searches happen once a minute.
            int older = OlderActiveRequests * host.Count(olderActive.ContainsKey) + queueRequests.GetValueOrDefault(host.Key);
            // Up to a minute apart, they have their own pace; beyond that they happen every round.
            double left = perHour - older * (TimeSpan.FromHours(1) / OlderActiveInterval);
            TimeSpan affordable = left > 0 && TimeSpan.FromHours(count / left) is var fast && fast <= OlderActiveInterval ? fast : TimeSpan.FromHours((count + older) / Math.Max(1, perHour));
            if (affordable > interval) interval = affordable;
        }
        return interval;
    }

    private WorkflowRun? Find((GitHubRepository Repository, long Id)? run) =>
        run is { } value ? Current.Runs.FirstOrDefault(item => item.Id == value.Id && item.Repository.Equals(value.Repository)) : null;

    private void Update(Func<BuildsSnapshot, BuildsSnapshot> change) => Volatile.Write(ref current, change(current));
    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}
