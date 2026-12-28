using BuildPane.Core.Abstractions;
using BuildPane.Core.Models;

namespace BuildPane.Runner.Supervision;

/// <summary>Lists what a job is running, and ends one of those processes on request.</summary>
public sealed class JobProcesses(IProcessSampler processes, IProcessControl control, ISecretRedactor redactor, TimeProvider time)
{
    /// <summary>The program that the listener starts for every job. Everything below it belongs to the job.</summary>
    internal const string WorkerName = "Runner.Worker";
    internal const int MaxProcesses = 200;
    internal const int MaxCommandLine = 300;
    private static readonly TimeSpan MinimumInterval = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan MaximumInterval = TimeSpan.FromSeconds(30);

    private readonly object gate = new();
    private ProcessTree? previous;
    private ProcessTree? last;
    private DateTimeOffset previousAt;
    private DateTimeOffset lastAt;

    public DashboardCommandResult List(RunnerState? runner, Guid? jobId)
    {
        if (Problem(runner, jobId) is { } problem) return problem;
        if (Sample() is not { } sample) return new(false, "Processes cannot be read on this system.");
        var found = new List<JobProcess>();
        foreach ((ProcessUsage process, int depth) in OfJob(sample.Tree, runner!).Take(MaxProcesses))
        {
            if (control.Describe(process.Id) is not { } description) continue;
            double? cpu = sample.Previous is { } before ? ProcessTree.Percent(sample.Tree.Used(process, before), sample.Passed) : null;
            found.Add(new(new(process.Id, process.Started), depth, Clean(description.Name), description.CommandLine is null ? null : Clean(description.CommandLine), cpu, process.Memory, process.StartedAt));
        }
        return new(true) { Processes = found };
    }

    public DashboardCommandResult End(RunnerState? runner, Guid? jobId, ProcessReference? reference)
    {
        if (reference is null) return new(false, "A process is required.");
        if (Problem(runner, jobId) is { } problem) return problem;
        if (processes.Sample() is not { } sample) return new(false, "Processes cannot be read on this system.");
        // The list has none of the runner's own processes, so neither can be ended here, whatever a client sends.
        if (!OfJob(new(sample), runner!).Any(item => item.Process.Id == reference.Id && item.Process.Started == reference.Started))
            return new(false, "That process has already ended, or does not belong to the job.");
        string? failure = control.EndTree(reference.Id, reference.Started);
        return new(failure is null, failure);
    }

    private static DashboardCommandResult? Problem(RunnerState? runner, Guid? jobId) =>
        runner is null ? new(false, "Unknown runner.")
        : runner.CurrentJob is not { CompletedAt: null } job || runner.ProcessId is null ? new(false, "The runner has no active job.")
        : jobId is not null && job.Id != jobId ? new(false, "That job has already finished; the runner is on another one.") : null;

    private IEnumerable<(ProcessUsage Process, int Depth)> OfJob(ProcessTree tree, RunnerState runner)
    {
        if (tree.Find(runner.ProcessId!.Value) is not { } listener) yield break;
        foreach (ProcessUsage worker in tree.Children(listener))
        {
            if (control.Describe(worker.Id)?.Name != WorkerName) continue;
            foreach ((ProcessUsage process, int depth) in tree.Below(worker))
                if (depth > 0) yield return (process, depth - 1);
        }
    }

    /// <summary>CPU use needs two samples. Several dashboards can ask at once, so very short intervals are not compared.</summary>
    private (ProcessTree Tree, ProcessTree? Previous, TimeSpan Passed)? Sample()
    {
        lock (gate)
        {
            if (processes.Sample() is not { } sample) return null;
            DateTimeOffset now = time.GetUtcNow();
            if (last is null || now - lastAt >= MinimumInterval)
            {
                previous = last;
                previousAt = lastAt;
                last = new(sample);
                lastAt = now;
                return (last, Comparable(now), now - previousAt);
            }
            return (new(sample), Comparable(now), now - previousAt);
        }
    }

    private ProcessTree? Comparable(DateTimeOffset now) => now - previousAt is var passed && passed >= MinimumInterval && passed <= MaximumInterval ? previous : null;

    // Redacts before shortening, because half a secret is no longer recognized.
    private string Clean(string text)
    {
        text = redactor.Redact(new string([.. text.Select(character => char.IsControl(character) ? ' ' : character)]));
        if (text.Length <= MaxCommandLine) return text;
        return text[..(char.IsHighSurrogate(text[MaxCommandLine - 2]) ? MaxCommandLine - 2 : MaxCommandLine - 1)] + "…";
    }
}
