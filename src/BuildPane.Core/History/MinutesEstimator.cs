using System.Runtime.InteropServices;
using BuildPane.Core.Abstractions;
using BuildPane.Core.Models;

namespace BuildPane.Core.History;

public sealed class MinutesEstimator(OSPlatform? platform = null, Architecture? architecture = null) : IMinutesEstimator
{
    public MinutesEstimate Estimate(JobExecution job, MinuteMultipliers multipliers, MinutePrices prices)
    {
        ArgumentNullException.ThrowIfNull(job);
        ArgumentNullException.ThrowIfNull(multipliers);
        ArgumentNullException.ThrowIfNull(prices);
        if (job.CompletedAt is null || job.Visibility == RepositoryVisibility.Public || job.Result == JobResult.Skipped)
            return new(0, 0) { Dollars = 0 };
        double seconds = job.ElapsedAt(job.CompletedAt.Value).TotalSeconds;
        int minutes = (int)Math.Min(int.MaxValue, Math.Max(1, Math.Ceiling(seconds / 60)));
        OSPlatform current = platform ?? (OperatingSystem.IsWindows() ? OSPlatform.Windows : OperatingSystem.IsMacOS() ? OSPlatform.OSX : OSPlatform.Linux);
        decimal multiplier = current == OSPlatform.Windows ? multipliers.Windows : current == OSPlatform.OSX ? multipliers.MacOS : multipliers.Linux;
        // An emulated BuildPane still runs its jobs on the computer's own processor.
        bool arm = (architecture ?? RuntimeInformation.OSArchitecture) == Architecture.Arm64;
        MinutePrices effective = prices.Effective();
        decimal? price = current == OSPlatform.OSX ? effective.MacOS : current == OSPlatform.Windows ? arm ? effective.WindowsArm : effective.Windows : arm ? effective.LinuxArm : effective.Linux;
        return new(minutes, minutes * multiplier) { Dollars = minutes * price };
    }
}
