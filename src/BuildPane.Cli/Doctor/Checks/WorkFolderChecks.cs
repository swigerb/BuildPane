using BuildPane.Cli.Commands;
using BuildPane.Cli.Dashboard.Panes;
using BuildPane.Core.Abstractions;

namespace BuildPane.Cli.Doctor.Checks;

public sealed class WorkFolderChecks(IConfigStore config) : IDoctorCheck
{
    public string Name => "Runner work size";

    public async Task<DoctorResult> CheckAsync(CancellationToken cancellationToken = default)
    {
        var configuration = await config.LoadAsync(cancellationToken);
        long? bytes = await CommandHelpers.WorkSizeAsync(configuration, cancellationToken);
        return bytes is { } measured ? new(Name, DoctorSeverity.Passed, $"Total _work: {Display.Capacity(measured)}.")
            : new(Name, DoctorSeverity.Warning, "Total _work is unavailable.");
    }
}
