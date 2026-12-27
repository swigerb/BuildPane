using System.Text.RegularExpressions;
using BuildPane.Core.Models;
using BuildPane.Runner.Supervision;

namespace BuildPane.Runner.Builds;

/// <summary>Finds queued jobs that a runner here should have taken, or that no runner here can take.</summary>
public static partial class QueueWatch
{
    public static IReadOnlyList<JobAlert> Check(IEnumerable<WorkflowJob> jobs, BuildTargets targets, IReadOnlyList<RunnerState> states, DateTimeOffset now) =>
        targets.Alerts.WaitingMinutes <= 0 ? [] : jobs.Select(job => Check(job, targets, states, now)).OfType<JobAlert>().ToArray();

    private static JobAlert? Check(WorkflowJob job, BuildTargets targets, IReadOnlyList<RunnerState> states, DateTimeOffset now)
    {
        // Without labels the job asks for a runner group, and which runners are in it is not known here.
        if (job is not { State: BuildState.Queued, RunnerName: null, Labels.Count: > 0, CreatedAt: { } created } || IsHosted(job.Labels)) return null;
        TimeSpan patience = TimeSpan.FromMinutes(targets.Alerts.WaitingMinutes);
        if (now - created < patience) return null;

        RunnerProfile[] matching = targets.Runners.Where(runner => BuildTargets.Serves(runner, job.Repository) &&
            job.Labels.All(label => RunnerLabels.Effective(runner.Labels).Contains(label, StringComparer.OrdinalIgnoreCase))).ToArray();
        if (matching.Length == 0)
            return new(JobAlertKind.NoMatchingRunner, job.Name, job.Repository.ToString(), null, created,
                $"Queued for {JobWatch.Duration(now - created)}; no runner here serves {job.Repository} with the labels {string.Join(", ", job.Labels)}", "buildpane runner add");
        foreach (RunnerProfile runner in matching)
        {
            if (states.FirstOrDefault(state => state.RunnerId == runner.Id) is not { Status: RunnerStatus.Listening } state) continue;
            // A runner that was busy until just now gets the same time to take the job.
            DateTimeOffset since = state.ChangedAt > created ? state.ChangedAt : created;
            if (now - since >= patience)
                return new(JobAlertKind.Waiting, job.Name, job.Repository.ToString(), runner.Id, since,
                    $"Queued for {JobWatch.Duration(now - created)} although {runner.Name} is listening", "buildpane doctor");
        }
        return null;
    }

    internal static bool IsHosted(IReadOnlyList<string> labels) =>
        !labels.Contains("self-hosted", StringComparer.OrdinalIgnoreCase) && labels.Any(label => HostedLabel().IsMatch(label));

    [GeneratedRegex(@"\A(?:ubuntu|windows|macos)-(?:latest|slim|[0-9])", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex HostedLabel();
}
