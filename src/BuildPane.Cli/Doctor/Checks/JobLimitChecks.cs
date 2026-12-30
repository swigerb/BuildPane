using BuildPane.Core.Abstractions;
using BuildPane.Core.Models;

namespace BuildPane.Cli.Doctor.Checks;

public sealed class JobLimitChecks(IConfigStore config, IProcessLimiter limiter) : IDoctorCheck
{
    public string Name => "Job limits";

    public async Task<DoctorResult> CheckAsync(CancellationToken cancellationToken = default)
    {
        BuildPaneConfig settings = await config.LoadAsync(cancellationToken);
        JobLimitSettings[] limits = [.. settings.Runners.Select(runner => JobLimitSettings.Effective(settings.Settings.Jobs, runner.Jobs)).DefaultIfEmpty(JobLimitSettings.Effective(settings.Settings.Jobs, null))];
        if (!limits.Any(limit => limit.HasPriority || limit.HasCpuLimit)) return new(Name, DoctorSeverity.Passed, "Off; jobs can use the whole computer.");
        return limits.Select(limiter.Check).FirstOrDefault(problem => problem is not null) is { } impossible
            ? new(Name, DoctorSeverity.Warning, "Jobs run without the processor limit: " + impossible)
            : new(Name, DoctorSeverity.Passed, "On. The output of a job says when a limit could not be applied.");
    }
}
