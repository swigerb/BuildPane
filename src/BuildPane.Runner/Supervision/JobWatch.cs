using System.Globalization;
using BuildPane.Core.Abstractions;
using BuildPane.Core.Models;

namespace BuildPane.Runner.Supervision;

/// <summary>
/// Finds running jobs that are slow or possibly stuck. Alerts are worked out again on every update, so they clear by
/// themselves. Not safe for concurrent use.
/// </summary>
public sealed class JobWatch(IProcessSampler processes)
{
    internal static readonly TimeSpan SampleInterval = TimeSpan.FromSeconds(10);

    /// <summary>The runner's own idle processes stay well below this share of one core.</summary>
    internal const double BusyCores = 0.02;

    /// <summary>Keeps jobs of a few seconds from being called slow.</summary>
    internal static readonly TimeSpan MinimumDelay = TimeSpan.FromMinutes(1);

    private readonly Dictionary<Guid, DateTimeOffset> lastBusy = [];
    private Dictionary<int, ProcessUsage>? previous;
    private DateTimeOffset sampledAt;

    public IReadOnlyList<JobAlert> Update(IReadOnlyList<RunnerState> runners, BuildPaneSettings settings, DateTimeOffset now)
    {
        RunnerState[] active = runners.Where(runner => runner.CurrentJob is { CompletedAt: null }).ToArray();
        foreach (Guid ended in lastBusy.Keys.Where(id => active.All(runner => runner.CurrentJob!.Id != id)).ToArray()) lastBusy.Remove(ended);
        if (settings.Alerts.StuckMinutes > 0) Measure(active, settings, now);
        return active.Select(runner => Check(runner, settings.Alerts, now)).OfType<JobAlert>().ToArray();
    }

    private JobAlert? Check(RunnerState runner, AlertSettings settings, DateTimeOffset now)
    {
        JobExecution job = runner.CurrentJob!;
        if (settings.StuckMinutes > 0 && lastBusy.TryGetValue(job.Id, out DateTimeOffset quiet))
        {
            if (runner.LastOutputAt > quiet) quiet = runner.LastOutputAt.Value;
            if (now - quiet >= TimeSpan.FromMinutes(settings.StuckMinutes))
                return new(JobAlertKind.Stuck, job.JobName, job.Repository, runner.RunnerId, quiet, $"No new output and almost no CPU use for {Duration(now - quiet)}", "buildpane watch");
        }
        if (settings.SlowMultiplier > 0 && job.AverageDuration is { } usual && usual > TimeSpan.Zero)
        {
            TimeSpan limit = TimeSpan.FromSeconds(Math.Max(usual.TotalSeconds * settings.SlowMultiplier, (usual + MinimumDelay).TotalSeconds));
            if (job.ElapsedAt(now) > limit)
                return new(JobAlertKind.Slow, job.JobName, job.Repository, runner.RunnerId, job.StartedAt + limit, $"Running for {Duration(job.ElapsedAt(now))}, usually takes {Duration(usual)}", "buildpane watch");
        }
        return null;
    }

    private void Measure(RunnerState[] active, BuildPaneSettings settings, DateTimeOffset now)
    {
        if (active.Length == 0) { previous = null; return; }
        foreach (RunnerState runner in active) lastBusy.TryAdd(runner.CurrentJob!.Id, now);
        TimeSpan passed = now - sampledAt;
        if (previous is not null && passed >= TimeSpan.Zero && passed < SampleInterval) return;

        Dictionary<int, ProcessUsage>? current = null;
        if (processes.Sample() is { } sample)
        {
            current = [];
            foreach (ProcessUsage process in sample) current[process.Id] = process;
        }
        // After a long gap the computer was probably asleep, which says nothing about the job.
        TimeSpan gap = TimeSpan.FromSeconds(Math.Max(60, settings.MetricsIntervalSeconds * 3d));
        bool comparable = previous is not null && passed > TimeSpan.Zero && passed <= gap;
        ILookup<int, ProcessUsage>? children = current?.Values.ToLookup(process => process.ParentId);
        foreach (RunnerState runner in active)
        {
            // Without a measurement there is no proof of a stuck job, so it counts as busy.
            if (!comparable || current is null || runner.ProcessId is not { } root || !current.TryGetValue(root, out ProcessUsage listener) ||
                Used(listener, children!, previous!).TotalSeconds >= passed.TotalSeconds * BusyCores) lastBusy[runner.CurrentJob!.Id] = now;
        }
        previous = current;
        sampledAt = now;
    }

    /// <summary>CPU time that a process and everything below it used since the previous sample.</summary>
    private static TimeSpan Used(ProcessUsage root, ILookup<int, ProcessUsage> children, Dictionary<int, ProcessUsage> previous)
    {
        TimeSpan used = TimeSpan.Zero;
        var seen = new HashSet<int> { root.Id };
        var pending = new Stack<ProcessUsage>([root]);
        while (pending.TryPop(out ProcessUsage process))
        {
            TimeSpan before = previous.TryGetValue(process.Id, out ProcessUsage old) && old.Started == process.Started ? old.Cpu : TimeSpan.Zero;
            if (process.Cpu > before) used += process.Cpu - before;
            // An older process below a newer one only has a parent id that was reused.
            foreach (ProcessUsage child in children[process.Id])
                if (child.Started >= process.Started && seen.Add(child.Id)) pending.Push(child);
        }
        return used;
    }

    internal static string Duration(TimeSpan value) => value.TotalHours >= 1
        ? string.Create(CultureInfo.InvariantCulture, $"{(int)value.TotalHours}h {value.Minutes:00}m")
        : value.TotalMinutes >= 1 ? string.Create(CultureInfo.InvariantCulture, $"{(int)value.TotalMinutes}m") : string.Create(CultureInfo.InvariantCulture, $"{(int)value.TotalSeconds}s");
}
