using BuildPane.Core.Models;

namespace BuildPane.Core.Abstractions;

public interface IHostMetricsProvider
{
    /// <summary>
    /// Takes one sample. CPU usage covers the time since the previous call. Values that cannot be read are null or left
    /// out; this never throws for them.
    /// </summary>
    /// <param name="diskPaths">Runner work directories. Paths that do not exist yet use their nearest parent.</param>
    ValueTask<HostMetricsSnapshot> SampleAsync(
        IReadOnlyList<string> diskPaths,
        long lowDiskThresholdBytes,
        CancellationToken cancellationToken = default);
}
