using BuildPane.Core.Abstractions;
using BuildPane.Platform.Ipc;

namespace BuildPane.Cli.Doctor.Checks;

public sealed class SocketPathChecks(IAppPaths paths) : IDoctorCheck
{
    public string Name => "Daemon socket path";

    public Task<DoctorResult> CheckAsync(CancellationToken cancellationToken = default)
    {
        string? problem = RunnerBridge.SocketPathProblem(paths.RuntimeDirectory);
        return Task.FromResult(problem is null
            ? new DoctorResult(Name, DoctorSeverity.Passed, "The daemon endpoint path is valid.")
            : new DoctorResult(Name, DoctorSeverity.Failed, problem));
    }
}
