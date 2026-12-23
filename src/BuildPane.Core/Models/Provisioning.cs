namespace BuildPane.Core.Models;

public sealed record AddRunnerRequest
{
    public required string Name { get; init; }
    public required RunnerScope Scope { get; init; }
    public required string Target { get; init; }
    public string GitHubUrl { get; init; } = "https://github.com";
    public IReadOnlyList<string> Labels { get; init; } = [];
    public string? RunnerGroup { get; init; }
    public string? InstallDirectory { get; init; }
    public string? WorkDirectory { get; init; }
    public bool Ephemeral { get; init; }

    /// <summary>Replace a runner with the same name on GitHub.</summary>
    public bool Replace { get; init; }

    /// <summary>Null asks the GitHub CLI for one.</summary>
    public SecretValue? RegistrationToken { get; init; }
}

public enum ProvisioningStage
{
    ResolvingRelease,
    Downloading,
    Verifying,
    Extracting,
    Registering,
    InstallingHooks,
    SavingConfiguration,
}

/// <param name="Download">Set while downloading.</param>
public sealed record ProvisioningProgress(ProvisioningStage Stage, DownloadProgress? Download = null);

/// <param name="Hooks">Hook problems do not fail provisioning; show the message to the user.</param>
public sealed record ProvisioningResult(RunnerProfile Profile, string RunnerVersion, HookStatus Hooks);
