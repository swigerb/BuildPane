using BuildPane.Core.Abstractions;
using BuildPane.Core.Models;
using BuildPane.Runner.Distribution;

namespace BuildPane.Cli.Doctor.Checks;

public sealed class RunnerSupportChecks(IConfigStore config, RunnerSupportReader support, ISupervisorLock supervisorLock, TimeProvider time) : IDoctorCheck
{
    public string Name => "Runner versions";

    public async Task<DoctorResult> CheckAsync(CancellationToken cancellationToken = default)
    {
        BuildPaneConfig configuration = await config.LoadAsync(cancellationToken);
        bool supervised = supervisorLock.IsHeld();
        RunnerProfile[] stopped = [.. configuration.Runners.Where(runner => runner.Enabled && runner.Removing is null && (runner.Paused || !supervised))];
        if (stopped.Length == 0) return new(Name, DoctorSeverity.Passed, "No paused or stopped runners; running ones update themselves.");
        IReadOnlyList<RunnerSupport> found = await support.ReadAsync(stopped, cancellationToken);
        string[] warnings = [.. found.Select(item => item.Warning(time.GetUtcNow())).OfType<string>()];
        if (warnings.Length > 0) return new(Name, DoctorSeverity.Warning, string.Join("; ", warnings) + ".");
        return new(Name, DoctorSeverity.Passed, found.Count == 0 ? "GitHub gave no end date for the versions of paused or stopped runners."
            : $"GitHub gives jobs to the versions of paused and stopped runners until {found.Min(item => item.EndsAt).UtcDateTime:yyyy-MM-dd} or longer.");
    }
}
