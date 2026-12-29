using BuildPane.Core.Abstractions;

namespace BuildPane.Cli.Doctor.Checks;

public sealed class LogChecks(IAppPaths paths) : IDoctorCheck
{
    public string Name => "Log files";

    public Task<DoctorResult> CheckAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(new DoctorResult(Name, DoctorSeverity.Passed, $"{paths.LogsDirectory}: daemon.log has BuildPane's messages, jobs.log the latest job output."));
}
