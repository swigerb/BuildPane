using BuildPane.Core.Models;

namespace BuildPane.Core.Abstractions;

public interface IMinutesEstimator
{
    /// <summary>Returns zero for public repositories, skipped jobs and jobs that have not completed.</summary>
    MinutesEstimate Estimate(JobExecution job, MinuteMultipliers multipliers, MinutePrices prices);
}
