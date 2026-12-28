using System.Globalization;
using BuildPane.Core.Abstractions;
using BuildPane.Core.Models;

namespace BuildPane.Runner.Supervision;

/// <summary>
/// Measures running jobs, and finds those that are slow or possibly stuck. Alerts are worked out again on every update, so they clear by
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
    private readonly Dictionary<Guid, (double? Cpu, long Memory)> usage = [];
    private ProcessTree? previous;
    private DateTimeOffset sampledAt;

    public IReadOnlyList<JobAlert> Update(IReadOnlyList<RunnerState> runners, BuildPaneSettings settings, DateTimeOffset now)
    {
        RunnerState[] active = runners.Where(runner => runner.CurrentJob is { CompletedAt: null }).ToArray();
        foreach (Guid ended in lastBusy.Keys.Where(id => active.All(runner => runner.CurrentJob!.Id != id)).ToArray()) lastBusy.Remove(ended);
        Measure(active, settings, now);
        return active.Select(runner => Check(runner, settings.Alerts, now)).OfType<JobAlert>().ToArray();
    }

    /// <summary>Adds what a busy runner used at the last measurement.</summary>
    internal RunnerState WithUsage(RunnerState runner) => runner.CurrentJob is { CompletedAt: null } job && usage.TryGetValue(job.Id, out (double? Cpu, long Memory) measured)
        ? runner with { CpuPercent = measured.Cpu, MemoryBytes = measured.Memory } : runner;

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
        if (active.Length == 0) { previous = null; usage.Clear(); return; }
        foreach (RunnerState runner in active) lastBusy.TryAdd(runner.CurrentJob!.Id, now);
        TimeSpan passed = now - sampledAt;
        if (previous is not null && passed >= TimeSpan.Zero && passed < SampleInterval) return;

        ProcessTree? current = processes.Sample() is { } sample ? new(sample) : null;
        // After a long gap the computer was probably asleep, which says nothing about the job.
        TimeSpan gap = TimeSpan.FromSeconds(Math.Max(60, settings.MetricsIntervalSeconds * 3d));
        bool comparable = previous is not null && passed > TimeSpan.Zero && passed <= gap;
        usage.Clear();
        foreach (RunnerState runner in active)
        {
            Guid job = runner.CurrentJob!.Id;
            if (runner.ProcessId is not { } root || current?.Find(root) is not { } listener)
            {
                // Without a measurement there is no proof of a stuck job, so it counts as busy.
                lastBusy[job] = now;
                continue;
            }
            ProcessUsage[] tree = [.. current.Below(listener).Select(item => item.Process)];
            TimeSpan? used = comparable ? tree.Aggregate(TimeSpan.Zero, (sum, process) => sum + ProcessTree.Used(process, previous!)) : null;
            if (used is not { } cpu || cpu.TotalSeconds >= passed.TotalSeconds * BusyCores) lastBusy[job] = now;
            usage[job] = (used is { } time ? ProcessTree.Percent(time, passed) : null, tree.Sum(process => process.Memory));
        }
        previous = current;
        sampledAt = now;
    }

    internal static string Duration(TimeSpan value) => value.TotalHours >= 1
        ? string.Create(CultureInfo.InvariantCulture, $"{(int)value.TotalHours}h {value.Minutes:00}m")
        : value.TotalMinutes >= 1 ? string.Create(CultureInfo.InvariantCulture, $"{(int)value.TotalMinutes}m") : string.Create(CultureInfo.InvariantCulture, $"{(int)value.TotalSeconds}s");
}
