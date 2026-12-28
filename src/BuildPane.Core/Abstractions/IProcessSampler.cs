namespace BuildPane.Core.Abstractions;

/// <param name="Started">Only comparable with other values from the same computer; it tells reused ids apart.</param>
/// <param name="Cpu">User and kernel time since the process started, without its children.</param>
/// <param name="Memory">Bytes of physical memory in use.</param>
/// <param name="EndedCpu">Linux only: the time of children that ended, including theirs, so that work done by short-lived processes counts.</param>
public readonly record struct ProcessUsage(int Id, int ParentId, long Started, TimeSpan Cpu, long Memory = 0, DateTimeOffset? StartedAt = null, TimeSpan EndedCpu = default);

public interface IProcessSampler
{
    /// <summary>
    /// Usage of every process this account can see, or null where it cannot be read. Never throws for that.
    /// </summary>
    IReadOnlyList<ProcessUsage>? Sample();
}
