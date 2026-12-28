namespace BuildPane.Core.Models;

public sealed record BuildPaneConfig
{
    public const int CurrentSchemaVersion = 1;

    public int SchemaVersion { get; init; } = CurrentSchemaVersion;
    public IReadOnlyList<RunnerProfile> Runners { get; init; } = [];
    public BuildPaneSettings Settings { get; init; } = new();
    public HookSettings Hooks { get; init; } = new();
    public NotificationSettings Notifications { get; init; } = new();
    public McpSettings Mcp { get; init; } = new();
}

public sealed record HookSettings
{
    public bool IgnoreChainedHookExitCode { get; init; }
}

/// <summary>Notifications of the desktop, sent by the daemon, or of the terminal, sent by an open dashboard. Off unless asked for.</summary>
public sealed record NotificationSettings
{
    /// <summary>Notify when a job fails.</summary>
    public bool OnFailure { get; init; }

    /// <summary>Notify when any job finishes, whatever its result.</summary>
    public bool OnComplete { get; init; }

    /// <summary>Notify when a job gets a <see cref="JobAlert"/>.</summary>
    public bool OnAlert { get; init; }
}

/// <summary>The server that AI assistants use, <c>buildpane mcp</c>.</summary>
public sealed record McpSettings
{
    /// <summary>Offer the tools that change something, such as pausing a runner or canceling a job. Off unless asked for.</summary>
    public bool AllowActions { get; init; }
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

    /// <summary>
    /// More repositories to list builds for, besides those of configured runners: <c>owner/repo</c>, or
    /// <c>host/owner/repo</c> on GitHub Enterprise.
    /// </summary>
    public IReadOnlyList<string> Repositories { get; init; } = [];

    public AlertSettings Alerts { get; init; } = new();
}

/// <summary>Cost of a minute relative to a 2-core Linux x64 hosted runner. The defaults are round numbers; GitHub's
/// published prices give slightly different ratios.</summary>
public sealed record MinuteMultipliers
{
    public decimal Linux { get; init; } = 1m;
    public decimal Windows { get; init; } = 2m;
    public decimal MacOS { get; init; } = 10m;
}
