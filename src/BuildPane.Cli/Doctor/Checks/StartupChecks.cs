using BuildPane.Core.Abstractions;
using BuildPane.Core.Models;

namespace BuildPane.Cli.Doctor.Checks;

public sealed class StartupChecks(IStartupManager startup) : IDoctorCheck
{
    public string Name => "Startup registration";

    public async Task<DoctorResult> CheckAsync(CancellationToken cancellationToken = default)
    {
        StartupStatus status = await startup.GetStatusAsync(cancellationToken);
        return !status.IsEnabled ? new(Name, DoctorSeverity.Warning, "Startup is disabled.")
            : !status.IsHealthy ? new(Name, DoctorSeverity.Failed, status.Detail ?? "Startup registration is unhealthy.")
            : new(Name, DoctorSeverity.Passed, status.Detail ?? $"Startup enabled ({status.Mode}).");
    }
}
