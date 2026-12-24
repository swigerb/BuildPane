namespace BuildPane.Core.Models;

/// <summary>Null values could not be measured; show them as unavailable, not as zero.</summary>
public sealed record HostMetricsSnapshot
{
    public required DateTimeOffset SampledAt { get; init; }

    /// <summary>0-100 across all cores. Null on the first sample, which has no interval to compare with.</summary>
    public double? CpuPercent { get; init; }

    public long? MemoryUsedBytes { get; init; }
    public long? MemoryTotalBytes { get; init; }
    public IReadOnlyList<DiskMetrics> Disks { get; init; } = [];
}

/// <param name="Path">The work directory that was asked about.</param>
/// <param name="IsLow">Free space is below the configured threshold.</param>
public sealed record DiskMetrics(string Path, long FreeBytes, long TotalBytes, bool IsLow)
{
    /// <summary>Size of the files below <see cref="Path"/>. Null until it has been measured.</summary>
    public long? WorkBytes { get; init; }
}
