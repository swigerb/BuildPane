namespace BuildPane.Core.Models;

/// <summary>Allowed transitions are listed in docs/architecture.md.</summary>
public enum RunnerStatus
{
    Stopped,
    Starting,
    Listening,
    Busy,

    /// <summary>A stop or restart is pending and waits for the active job to finish.</summary>
    Draining,
    Stopping,

    /// <summary>An ephemeral runner finished its job and is being registered again.</summary>
    Recycling,

    /// <summary>The runner is replacing its own binaries.</summary>
    Updating,

    /// <summary>The listener is alive but lost its connection to GitHub.</summary>
    Reconnecting,

    /// <summary>The listener crashed; the next start is at <see cref="RunnerState.NextRetryAt"/>.</summary>
    BackingOff,

    /// <summary>A registration token is needed and could not be obtained unattended.</summary>
    NeedsRegistration,

    /// <summary>Retrying cannot help; see <see cref="RunnerState.Message"/>.</summary>
    Faulted,

    /// <summary>
    /// Stopped by a pause and kept stopped, also across restarts, until resumed; see <see cref="RunnerProfile.Paused"/>.
    /// </summary>
    Paused,
}

public sealed record RunnerState
{
    public required string RunnerId { get; init; }
    public required string Name { get; init; }
    public required string Target { get; init; }
    public required RunnerStatus Status { get; init; }
    public required DateTimeOffset ChangedAt { get; init; }
    /// <summary>Custom labels only; <see cref="RunnerLabels.Effective"/> adds the ones GitHub assigns.</summary>
    public IReadOnlyList<string> Labels { get; init; } = [];
    public bool Ephemeral { get; init; }

    /// <summary>Redacted explanation of the status, for display.</summary>
    public string? Message { get; init; }

    /// <summary>Set while a rule, and not the user, keeps this runner from taking new jobs. <see cref="Message"/> says so too.</summary>
    public RunnerHold? Hold { get; init; }

    public string? RunnerVersion { get; init; }
    public int? ProcessId { get; init; }
    public DateTimeOffset? StartedAt { get; init; }
    public DateTimeOffset? NextRetryAt { get; init; }
    public int ConsecutiveFailures { get; init; }
    public JobExecution? CurrentJob { get; init; }
    public JobExecution? LastJob { get; init; }

    /// <summary>When the current or last job last wrote something.</summary>
    public DateTimeOffset? LastOutputAt { get; init; }

    /// <summary>What the runner and its job use while it is busy: 0-100 across all cores. Null when it was not measured.</summary>
    public double? CpuPercent { get; init; }

    public long? MemoryBytes { get; init; }
}
