namespace BuildPane.Core.Abstractions;

/// <param name="Started">Only comparable with other values from the same computer; it tells reused ids apart.</param>
/// <param name="Cpu">User and kernel time since the process started.</param>
public readonly record struct ProcessUsage(int Id, int ParentId, long Started, TimeSpan Cpu);

public interface IProcessSampler
{
    /// <summary>
    /// CPU time of every process this account can see, or null where it cannot be read. Never throws for that.
    /// </summary>
    IReadOnlyList<ProcessUsage>? Sample();
}
