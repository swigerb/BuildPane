using BuildPane.Core.Models;

namespace BuildPane.Core.Abstractions;

/// <summary>Gives processes less of the computer. What they start later gets the same.</summary>
public interface IProcessLimiter
{
    /// <summary>Can be called again for the same job, to include what was started just before the first call.</summary>
    /// <param name="tree">The first process of the job, and then those below it.</param>
    /// <returns>What could not be done, for a person, or null.</returns>
    Task<string?> LimitAsync(Guid job, IReadOnlyList<ProcessUsage> tree, JobLimitSettings limits, CancellationToken cancellationToken = default);

    /// <summary>Forgets a job that ended.</summary>
    void Release(Guid job);

    /// <summary>Why these limits cannot work on this computer, or null as far as can be told without a job.</summary>
    string? Check(JobLimitSettings limits);
}
