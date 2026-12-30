namespace BuildPane.Core.Models;

public sealed record BuildPaneConfig
{
    public const int CurrentSchemaVersion = 1;

    public int SchemaVersion { get; init; } = CurrentSchemaVersion;
    public IReadOnlyList<RunnerProfile> Runners { get; init; } = [];

    /// <summary>Other machines to show next to this one.</summary>
    public IReadOnlyList<MachineProfile> Machines { get; init; } = [];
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
    /// <summary>Notify when a job fails, or ends without a clear result.</summary>
    public bool OnFailure { get; init; }

    /// <summary>Notify when any job finishes, whatever its result.</summary>
    public bool OnComplete { get; init; }

    /// <summary>Notify when a job gets a <see cref="JobAlert"/>.</summary>
    public bool OnAlert { get; init; }

    /// <summary>Notify when a disk with a work folder falls below <see cref="BuildPaneSettings.LowDiskThresholdGigabytes"/>.</summary>
    public bool OnLowDisk { get; init; }

    [System.Text.Json.Serialization.JsonIgnore] public bool Any => OnFailure || OnComplete || OnAlert || OnLowDisk;
}

/// <summary>The server that AI assistants use, <c>buildpane mcp</c>.</summary>
public sealed record McpSettings
{
    /// <summary>Offer the tools that change something, such as pausing a runner or canceling a job. Off unless asked for.</summary>
    public bool AllowActions { get; init; }
}

/// <summary>Cleaning by itself, like <c>buildpane clean</c>. Off unless asked for.</summary>
public sealed record CleanupSettings
{
    /// <summary>Clean the work folders of idle runners when less than this is free. 0 turns it off.</summary>
    public int BelowGigabytes { get; init; }

    /// <summary>Leave checkouts alone that were used within this many days.</summary>
    public int OlderThanDays { get; init; } = 1;
}

/// <summary>The full logs of finished jobs on this computer.</summary>
public sealed record JobLogSettings
{
    /// <summary>All logs together. The oldest ones are removed first. 0 keeps none.</summary>
    public int Megabytes { get; init; } = 500;

    /// <summary>Never longer than the history of the job. 0 keeps them as long as the history.</summary>
    public int Days { get; init; } = 30;
}

public sealed record BuildPaneSettings
{
    /// <summary>Overrides where new runners are installed. Must not contain whitespace.</summary>
    public string? RunnersDirectory { get; init; }

    public int LowDiskThresholdGigabytes { get; init; } = 10;
    public int MetricsIntervalSeconds { get; init; } = 2;
    /// <summary>Keep the machine from going to sleep by itself while a job runs.</summary>
    public bool KeepAwake { get; init; } = true;
    /// <summary>When runners take no new jobs.</summary>
    public IReadOnlyList<QuietHours> QuietHours { get; init; } = [];
    public BatterySettings Battery { get; init; } = new();
    public CleanupSettings Cleanup { get; init; } = new();
    public JobLogSettings JobLogs { get; init; } = new();
    /// <summary>How much of the computer jobs may use. Everything unless set.</summary>
    public JobLimitSettings Jobs { get; init; } = new();
    public int LogBufferLines { get; init; } = 2000;

    /// <summary>0 keeps history forever.</summary>
    public int HistoryRetentionDays { get; init; } = 365;

    public MinuteMultipliers MinuteMultipliers { get; init; } = new();
    public MinutePrices MinutePrices { get; init; } = new();

    /// <summary>
    /// More repositories to list builds for, besides those of configured runners: <c>owner/repo</c>, or
    /// <c>host/owner/repo</c> on GitHub Enterprise.
    /// </summary>
    public IReadOnlyList<string> Repositories { get; init; } = [];

    public AlertSettings Alerts { get; init; } = new();
    /// <summary>Look for a newer BuildPane once a day while a dashboard is open.</summary>
    public bool CheckForUpdates { get; init; } = true;
    public ColorTheme Theme { get; init; }
}

/// <summary>Cost of a minute relative to a 2-core Linux x64 hosted runner. The defaults are round numbers; GitHub's
/// published prices give slightly different ratios.</summary>
public sealed record MinuteMultipliers
{
    public decimal Linux { get; init; } = 1m;
    public decimal Windows { get; init; } = 2m;
    public decimal MacOS { get; init; } = 10m;
}

/// <summary>US dollars for a minute on GitHub's standard runners. A price that is not set follows <see cref="Published"/>,
/// so a saved configuration does not keep outdated defaults.</summary>
public sealed record MinutePrices
{
    /// <summary>GitHub's prices for private repositories as of 2026-12-25:
    /// https://docs.github.com/en/billing/reference/actions-runner-pricing</summary>
    public static MinutePrices Published { get; } = new() { Linux = 0.006m, LinuxArm = 0.005m, Windows = 0.010m, WindowsArm = 0.010m, MacOS = 0.062m };

    public decimal? Linux { get; init; }
    public decimal? LinuxArm { get; init; }
    public decimal? Windows { get; init; }
    public decimal? WindowsArm { get; init; }
    public decimal? MacOS { get; init; }

    /// <summary>These prices, with the published ones where nothing is set.</summary>
    public MinutePrices Effective() => new()
    {
        Linux = Linux ?? Published.Linux, LinuxArm = LinuxArm ?? Published.LinuxArm, Windows = Windows ?? Published.Windows,
        WindowsArm = WindowsArm ?? Published.WindowsArm, MacOS = MacOS ?? Published.MacOS,
    };
}
