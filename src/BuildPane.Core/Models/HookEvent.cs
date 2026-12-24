namespace BuildPane.Core.Models;

public enum HookEventKind
{
    JobStarted,
    JobCompleted,
}

/// <summary>
/// Written by the generated job hooks as one JSON file per event. GitHub values are kept as strings because a
/// workflow controls them; treat every field as untrusted.
/// </summary>
public sealed record HookEvent
{
    public const int CurrentSchemaVersion = 1;

    public int SchemaVersion { get; init; } = CurrentSchemaVersion;
    public required HookEventKind Kind { get; init; }
    public required string RunnerId { get; init; }
    public required DateTimeOffset Timestamp { get; init; }
    public string? Repository { get; init; }
    public string? Workflow { get; init; }
    public string? Job { get; init; }
    public string? RunId { get; init; }
    public string? RunNumber { get; init; }
    public string? RefName { get; init; }
    public string? Sha { get; init; }
    public string? Actor { get; init; }
}

public enum HookInstallState
{
    NotInstalled,
    Installed,

    /// <summary>The scripts are missing or changed. A missing script fails every job on the runner.</summary>
    Damaged,

    /// <summary>Someone else changed the runner's hook settings after installation; they are left alone.</summary>
    Overridden,

    /// <summary>Hooks cannot work here, for example because of the PowerShell execution policy.</summary>
    Unsupported,

    /// <summary>BuildPane's previous scripts or policy need refreshing.</summary>
    Outdated,
}

/// <param name="ChainsExistingHooks">User hooks that existed before installation are called too.</param>
public sealed record HookStatus(HookInstallState State, bool ChainsExistingHooks = false, string? Message = null);
