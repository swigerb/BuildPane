using System.Diagnostics.CodeAnalysis;
using System.Text.RegularExpressions;

namespace BuildPane.Core.Models;

/// <summary>A repository on github.com or a GitHub Enterprise host. Both parts are validated.</summary>
public sealed partial record GitHubRepository
{
    private GitHubRepository(string host, string name) { Host = host; Name = name; }

    public string Host { get; }

    /// <summary><c>owner/repo</c>.</summary>
    public string Name { get; }

    public string Owner => Name[..Name.IndexOf('/')];

    public override string ToString() => Host == "github.com" ? Name : $"{Host}/{Name}";

    // GitHub treats repository names without regard to case.
    public bool Equals(GitHubRepository? other) => other is not null && Host == other.Host && string.Equals(Name, other.Name, StringComparison.OrdinalIgnoreCase);
    public override int GetHashCode() => HashCode.Combine(Host, StringComparer.OrdinalIgnoreCase.GetHashCode(Name));

    /// <summary>Accepts <c>owner/repo</c> and, for GitHub Enterprise, <c>host/owner/repo</c>.</summary>
    public static bool TryParse(string? text, [NotNullWhen(true)] out GitHubRepository? repository)
    {
        repository = null;
        string[] parts = (text ?? "").Split('/');
        if (parts.Length is not (2 or 3)) return false;
        return TryCreate(parts.Length == 3 ? parts[0] : "github.com", string.Join('/', parts[^2..]), out repository);
    }

    public static bool TryCreate(string host, string name, [NotNullWhen(true)] out GitHubRepository? repository)
    {
        repository = null;
        if (!HostPattern().IsMatch(host) || !NamePattern().IsMatch(name) || name.Split('/').Any(part => part is "." or "..")) return false;
        repository = new(host.ToLowerInvariant(), name);
        return true;
    }

    [GeneratedRegex(@"\A[A-Za-z0-9](?:[A-Za-z0-9.-]*[A-Za-z0-9])?\z", RegexOptions.CultureInvariant)]
    private static partial Regex HostPattern();

    [GeneratedRegex(@"\A[A-Za-z0-9_][A-Za-z0-9_.-]*/[A-Za-z0-9_.-]+\z", RegexOptions.CultureInvariant)]
    private static partial Regex NamePattern();
}

public enum BuildState
{
    /// <summary>A state this version does not know.</summary>
    Unknown,
    Queued,

    /// <summary>Held until someone approves it, or until a rule or another run lets it continue.</summary>
    Waiting,

    /// <summary>Finished without running, because someone has to approve it first.</summary>
    ActionRequired,
    Running,
    Succeeded,
    Failed,
    Canceled,
    Skipped,
}

/// <summary>A workflow run as GitHub reports it, on any runner.</summary>
public sealed record WorkflowRun
{
    public required long Id { get; init; }
    public required GitHubRepository Repository { get; init; }
    public required BuildState State { get; init; }
    public required DateTimeOffset CreatedAt { get; init; }
    public string Workflow { get; init; } = "";
    public string Title { get; init; } = "";
    public string? Branch { get; init; }
    public string? Event { get; init; }
    public string? Actor { get; init; }
    public long RunNumber { get; init; }
    public int Attempt { get; init; } = 1;
    public DateTimeOffset? StartedAt { get; init; }
    public DateTimeOffset? CompletedAt { get; init; }

    public bool IsActive => State is BuildState.Queued or BuildState.Waiting or BuildState.Running;
    public string Url => FormattableString.Invariant($"https://{Repository.Host}/{Repository.Name}/actions/runs/{Id}");
}

public enum BuildRunnerKind
{
    /// <summary>No runner has the job yet.</summary>
    None,

    /// <summary>A runner configured in BuildPane on this computer.</summary>
    Local,
    GitHubHosted,

    /// <summary>A self-hosted runner that BuildPane does not manage here.</summary>
    OtherSelfHosted,
}

public sealed record WorkflowJob
{
    public required long Id { get; init; }
    public required long RunId { get; init; }
    public required GitHubRepository Repository { get; init; }
    public required string Name { get; init; }
    public required BuildState State { get; init; }
    public IReadOnlyList<string> Labels { get; init; } = [];
    public string? RunnerName { get; init; }
    public string? RunnerGroup { get; init; }
    public BuildRunnerKind RunnerKind { get; init; }

    /// <summary>The configured runner, when <see cref="RunnerKind"/> is <see cref="BuildRunnerKind.Local"/>.</summary>
    public string? RunnerId { get; init; }

    public DateTimeOffset? CreatedAt { get; init; }
    public DateTimeOffset? StartedAt { get; init; }
    public DateTimeOffset? CompletedAt { get; init; }
    public IReadOnlyList<WorkflowStep> Steps { get; init; } = [];

    public string Url => FormattableString.Invariant($"https://{Repository.Host}/{Repository.Name}/actions/runs/{RunId}/job/{Id}");
}

public sealed record WorkflowStep(int Number, string Name, BuildState State, DateTimeOffset? StartedAt = null, DateTimeOffset? CompletedAt = null);

public enum BuildsErrorKind
{
    NotInstalled,
    NotAuthenticated,
    RateLimited,

    /// <summary>The account cannot see the repository or its Actions, or the repository does not exist.</summary>
    NoAccess,
    Unreachable,
    Other,
}

public sealed record BuildsError(BuildsErrorKind Kind, string Message, GitHubRepository? Repository = null, DateTimeOffset? RetryAt = null);

public sealed class BuildsException(BuildsError error) : BuildPaneException(error.Message)
{
    public BuildsError Error { get; } = error;

    /// <summary>The HTTP status, or null without an answer from GitHub.</summary>
    public int? Status { get; init; }
}

/// <summary>Requests left for this account on one host until <paramref name="ResetsAt"/>.</summary>
public sealed record GitHubRateLimit(int Limit, int Remaining, DateTimeOffset ResetsAt);

/// <summary>Everything the Builds tab draws. Replaced as a whole and never mutated.</summary>
public sealed record BuildsSnapshot
{
    public static BuildsSnapshot Empty { get; } = new();
    public IReadOnlyList<GitHubRepository> Repositories { get; init; } = [];

    /// <summary>False until the first round of requests has finished.</summary>
    public bool Loaded { get; init; }
    public int RepositoryCount { get; init; }

    /// <summary>Active runs first, then newest first.</summary>
    public IReadOnlyList<WorkflowRun> Runs { get; init; } = [];
    public IReadOnlyList<BuildsError> Errors { get; init; } = [];

    /// <summary>When GitHub last answered for any repository.</summary>
    public DateTimeOffset? UpdatedAt { get; init; }

    /// <summary>The run whose jobs are in <see cref="Jobs"/>; null until they have been loaded.</summary>
    public long? JobsRunId { get; init; }
    public IReadOnlyList<WorkflowJob> Jobs { get; init; } = [];
    public BuildsError? JobsError { get; init; }

    /// <summary>Jobs that wait for a runner, in the runs that have been active for a while.</summary>
    public IReadOnlyList<WorkflowJob> QueuedJobs { get; init; } = [];

    /// <summary>Why some queued jobs may be missing.</summary>
    public BuildsError? QueueError { get; init; }
}
