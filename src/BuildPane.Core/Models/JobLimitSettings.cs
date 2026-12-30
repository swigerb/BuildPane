using System.Text.Json.Serialization;

namespace BuildPane.Core.Models;

public enum JobPriority
{
    [JsonStringEnumMemberName("normal")] Normal,
    /// <summary>Other programs come first, and the job uses what they leave.</summary>
    [JsonStringEnumMemberName("low")] Low,
    /// <summary>The job gets almost nothing while other programs are busy.</summary>
    [JsonStringEnumMemberName("lowest")] Lowest,
}

/// <summary>How much of the computer jobs may use. For all runners, or for one, whose values then come first.</summary>
public sealed record JobLimitSettings
{
    public JobPriority? Priority { get; init; }

    /// <summary>Share of all processors together, 1 to 100. 100 is no limit.</summary>
    public int? CpuPercent { get; init; }

    /// <summary>What applies to the jobs of a runner, with nothing left open.</summary>
    public static JobLimitSettings Effective(JobLimitSettings all, JobLimitSettings? runner) => new()
    {
        Priority = runner?.Priority ?? all.Priority ?? JobPriority.Normal,
        CpuPercent = runner?.CpuPercent ?? all.CpuPercent ?? 100,
    };

    [JsonIgnore] public bool HasPriority => Priority is JobPriority.Low or JobPriority.Lowest;
    [JsonIgnore] public bool HasCpuLimit => CpuPercent is > 0 and < 100;
}
