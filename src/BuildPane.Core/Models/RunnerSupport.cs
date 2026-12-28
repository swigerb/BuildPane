using System.Globalization;

namespace BuildPane.Core.Models;

/// <summary>When GitHub stops giving jobs to the runner version that is installed for a runner.</summary>
/// <param name="EndsAt">GitHub's <c>runtime_deprecates_at</c> for this version.</param>
public sealed record RunnerSupport(string RunnerId, string Version, DateTimeOffset EndsAt)
{
    public static readonly TimeSpan WarnBefore = TimeSpan.FromDays(7);

    /// <summary>A running runner updates itself; a paused or stopped one cannot.</summary>
    public static bool Applies(RunnerStatus status) => status is RunnerStatus.Paused or RunnerStatus.Stopped;

    /// <summary>One sentence without its final period, or null while there is nothing to do.</summary>
    public string? Warning(DateTimeOffset now)
    {
        if (EndsAt - now > WarnBefore) return null;
        string date = EndsAt.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), command = $"Run 'buildpane runner update {RunnerId}'";
        return now < EndsAt ? $"{command} before {date}: then GitHub gives no more jobs to its version {Version}"
            : $"{command}: GitHub gives no jobs to its version {Version} since {date}";
    }
}

/// <param name="EndsAt">Null when GitHub has not scheduled an end.</param>
public sealed record RunnerVersionSupport(DateTimeOffset? EndsAt);
