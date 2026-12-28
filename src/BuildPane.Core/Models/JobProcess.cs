namespace BuildPane.Core.Models;

/// <summary>Identifies a process even when its id is used again.</summary>
/// <param name="Started">In units of the operating system.</param>
public sealed record ProcessReference(int Id, long Started);

/// <summary>One process that a job started. The runner's own processes are never listed.</summary>
/// <param name="Depth">0 for processes started by the runner itself.</param>
/// <param name="CommandLine">Redacted and shortened. Shown on request only; it does not belong in snapshots or in <c>--json</c>.</param>
/// <param name="CpuPercent">0-100 across all cores. Null until it was measured twice.</param>
public sealed record JobProcess(
    ProcessReference Reference,
    int Depth,
    string Name,
    string? CommandLine,
    double? CpuPercent,
    long MemoryBytes,
    DateTimeOffset? StartedAt);
