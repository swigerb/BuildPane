namespace BuildPane.Core.Models;

public sealed record BuildPaneConfig
{
    public const int CurrentSchemaVersion = 1;

    public int SchemaVersion { get; init; } = CurrentSchemaVersion;
    public IReadOnlyList<RunnerProfile> Runners { get; init; } = [];
    public BuildPaneSettings Settings { get; init; } = new();
    public HookSettings Hooks { get; init; } = new();
}

public sealed record HookSettings
{
    public bool IgnoreChainedHookExitCode { get; init; }
}

public sealed record BuildPaneSettings
{
    /// <summary>Overrides where new runners are installed. Must not contain whitespace.</summary>
    public string? RunnersDirectory { get; init; }

    public int LowDiskThresholdGigabytes { get; init; } = 10;
    public int MetricsIntervalSeconds { get; init; } = 2;
    public int LogBufferLines { get; init; } = 2000;

    /// <summary>0 keeps history forever.</summary>
    public int HistoryRetentionDays { get; init; } = 365;

    public MinuteMultipliers MinuteMultipliers { get; init; } = new();
}

/// <summary>Cost of a minute relative to a 2-core Linux x64 hosted runner. Defaults follow GitHub's published prices.</summary>
public sealed record MinuteMultipliers
{
    public decimal Linux { get; init; } = 1m;
    public decimal Windows { get; init; } = 1.67m;
    public decimal MacOS { get; init; } = 10.33m;
}
