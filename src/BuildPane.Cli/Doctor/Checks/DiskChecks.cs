using BuildPane.Cli.Commands;
using BuildPane.Core.Abstractions;
using BuildPane.Core.Models;

namespace BuildPane.Cli.Doctor.Checks;

public sealed class DiskChecks(IConfigStore config, IHostMetricsProvider metrics, IAppPaths paths) : IDoctorCheck
{
    public string Name => "Available disk space";

    public async Task<DoctorResult> CheckAsync(CancellationToken cancellationToken = default)
    {
        BuildPaneConfig configuration = await config.LoadAsync(cancellationToken);
        HostMetricsSnapshot snapshot = await metrics.SampleAsync(CommandHelpers.DiskPaths(configuration, paths),
            (long)configuration.Settings.LowDiskThresholdGigabytes * 1024 * 1024 * 1024, cancellationToken);
        if (snapshot.Disks.Count == 0)
        {
            return new(Name, DoctorSeverity.Warning, "Disk space is unavailable.");
        }
        DiskMetrics[] low = snapshot.Disks.Where(disk => disk.IsLow).ToArray();
        return low.Length == 0 ? new(Name, DoctorSeverity.Passed, "Work disks have sufficient space.")
            : new(Name, DoctorSeverity.Failed, $"Low disk space: {string.Join(", ", low.Select(disk => disk.Path))}");
    }
}
