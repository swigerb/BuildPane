using BuildPane.Cli.Commands;
using BuildPane.Cli.Dashboard.Panes;
using BuildPane.Core.Abstractions;

namespace BuildPane.Cli.Doctor.Checks;

public sealed class WorkFolderChecks : IDoctorCheck
{
    private readonly IConfigStore config;
    private readonly TimeProvider time;
    private readonly Func<IReadOnlyList<string>, CancellationToken, Task<long?>>? measure;

    public WorkFolderChecks(IConfigStore config) : this(config, TimeProvider.System) { }

    internal WorkFolderChecks(IConfigStore config, TimeProvider time, Func<IReadOnlyList<string>, CancellationToken, Task<long?>>? measure = null)
    {
        this.config = config;
        this.time = time;
        this.measure = measure;
    }

    public string Name => "Runner work size";

    public async Task<DoctorResult> CheckAsync(CancellationToken cancellationToken = default)
    {
        var configuration = await config.LoadAsync(cancellationToken);
        var result = await CommandHelpers.WorkSizeResultAsync(configuration, cancellationToken, TimeSpan.FromSeconds(15), time, measure);
        if (result.TimedOut) return new(Name, DoctorSeverity.Warning, "Total _work measurement timed out after 15 seconds.");
        return result.Bytes is { } measured ? new(Name, DoctorSeverity.Passed, $"Total _work: {Display.Capacity(measured)}.")
            : new(Name, DoctorSeverity.Warning, "Total _work is unavailable (work folders are missing or unreadable).");
    }
}
