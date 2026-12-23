using System.Runtime.InteropServices;
using BuildPane.Core.Abstractions;
using BuildPane.Core.Models;

namespace BuildPane.Core.History;

public sealed class MinutesEstimator(OSPlatform? platform = null) : IMinutesEstimator
{
    public MinutesEstimate Estimate(JobExecution job, MinuteMultipliers multipliers)
    {
        ArgumentNullException.ThrowIfNull(job);
        ArgumentNullException.ThrowIfNull(multipliers);
        if (job.CompletedAt is null || job.Visibility == RepositoryVisibility.Public || job.Result == JobResult.Skipped)
            return new(0, 0);
        double seconds = job.ElapsedAt(job.CompletedAt.Value).TotalSeconds;
        int minutes = seconds <= 0 ? 0 : (int)Math.Min(int.MaxValue, Math.Ceiling(seconds / 60));
        OSPlatform current = platform ?? (OperatingSystem.IsWindows() ? OSPlatform.Windows : OperatingSystem.IsMacOS() ? OSPlatform.OSX : OSPlatform.Linux);
        decimal multiplier = current == OSPlatform.Windows ? multipliers.Windows : current == OSPlatform.OSX ? multipliers.MacOS : multipliers.Linux;
        return new(minutes, minutes * multiplier);
    }
}
