using System.ComponentModel;
using Spectre.Console.Cli;

namespace BuildPane.Cli.Commands;

/// <summary>Options that every command has.</summary>
public class GlobalSettings : CommandSettings
{
    [CommandOption("--no-input")]
    [Description("Never ask; fail and name the option that supplies the answer.")]
    public bool NoInput { get; init; }
}

public interface IJsonSettings
{
    bool Json { get; }
}

public class OutputSettings : GlobalSettings, IJsonSettings
{
    [CommandOption("--json")]
    [Description("Write clean JSON to standard output.")]
    public bool Json { get; init; }
}

public sealed class DoctorSettings : OutputSettings
{
    [CommandOption("--test-notification")]
    [Description("Also send a desktop notification.")]
    public bool TestNotification { get; init; }
}

public sealed class BuildsSettings : OutputSettings
{
    [CommandOption("--repository")]
    [Description("Only this repository (owner/repo), configured or not.")]
    public string? Repository { get; init; }

    [CommandOption("--active")]
    [Description("Only queued, waiting and running builds.")]
    public bool Active { get; init; }

    [CommandOption("--limit")]
    [Description("Maximum number of builds (default: 50).")]
    public int Limit { get; init; } = 50;
}

public sealed class VersionSettings : OutputSettings
{
    [CommandOption("--check")]
    [Description("Ask GitHub whether there is a newer version.")]
    public bool Check { get; init; }
}

public class WorkflowSettings : OutputSettings
{
    [CommandOption("--repository")]
    [Description("The repository (owner/repo). Not needed when BuildPane knows only one.")]
    public string? Repository { get; init; }
}

public sealed class WorkflowRunSettings : WorkflowSettings
{
    [CommandArgument(0, "<workflow>")]
    [Description("File name, name or ID of the workflow.")]
    public string Workflow { get; init; } = "";

    [CommandOption("--branch")]
    [Description("Branch or tag to run it on (default: the repository's default branch).")]
    public string? Branch { get; init; }

    [CommandOption("--input <NAME=VALUE>")]
    [Description("Value of an input. Repeat it for each one.")]
    public string[] Inputs { get; init; } = [];

    [CommandOption("--yes")]
    [Description("Start it without asking.")]
    public bool Yes { get; init; }
}

public class WatchSettings : OutputSettings
{
    [CommandOption("--no-tui")]
    [Description("Stream plain lines of text instead of opening the dashboard. Use this with a screen reader.")]
    public bool NoTui { get; init; }

    [CommandOption("--notify")]
    [Description("Send a terminal notification when a job finishes.")]
    public bool Notify { get; init; }
}

public sealed class DashboardSettings : WatchSettings
{
    [CommandOption("--skill")]
    [Description("Print a short guide for AI agents that use this command line, and exit.")]
    public bool Skill { get; init; }

    [CommandOption("--machine")]
    [Description("Show another machine that is listed under \"machines\" in config.json. View only.")]
    public string? Machine { get; init; }
}

public sealed class StartSettings : WatchSettings
{
    [CommandOption("--watch")]
    [Description("Attach to the daemon after starting it.")]
    public bool Watch { get; init; }
}

public sealed class StopSettings : GlobalSettings
{
    [CommandOption("--force")]
    [Description("Cancel active jobs instead of draining them.")]
    public bool Force { get; init; }
}

public sealed class CleanSettings : OutputSettings
{
    [CommandOption("--runner")]
    [Description("Configured runner ID; defaults to all runners.")]
    public string? Runner { get; init; }

    [CommandOption("--older-than")]
    [Description("Minimum age in days based on the newest entry (default: 7).")]
    public int OlderThan { get; init; } = 7;

    [CommandOption("--diag-only")]
    [Description("Clean only old diagnostic logs, not work folders.")]
    public bool DiagOnly { get; init; }

    [CommandOption("--dry-run")]
    [Description("Show what would be removed without changing files.")]
    public bool DryRun { get; init; }
}

public abstract class RegistrationSettings : GlobalSettings
{
    [CommandOption("--name")]
    [Description("Runner name.")]
    public string? Name { get; init; }

    [CommandOption("--scope")]
    [Description("Repository or organization.")]
    public string? Scope { get; init; }

    [CommandOption("--org|--organization")]
    [Description("Organization to register with.")]
    public string? Organization { get; init; }

    [CommandOption("--url|--github-url")]
    [Description("GitHub URL (defaults to https://github.com).")]
    public string GitHubUrl { get; init; } = "https://github.com";

    [CommandOption("--labels")]
    [Description("Comma-separated labels.")]
    public string? Labels { get; init; }

    [CommandOption("--group|--runner-group")]
    [Description("Runner group.")]
    public string? Group { get; init; }

    [CommandOption("--directory|--install-directory")]
    [Description("Custom installation directory without whitespace.")]
    public string? Directory { get; init; }

    [CommandOption("--work-directory")]
    [Description("Runner work directory.")]
    public string? WorkDirectory { get; init; }

    [CommandOption("--ephemeral")]
    [Description("Recycle after one job; unattended recycling requires gh authentication.")]
    public bool Ephemeral { get; init; }

    [CommandOption("--replace")]
    [Description("Replace an existing GitHub registration with the same name.")]
    public bool Replace { get; init; }

    [CommandOption("--allow-public|--confirm-public")]
    [Description("Explicitly accept the security risk of a public repository.")]
    public bool AllowPublic { get; init; }

    [CommandOption("--token-stdin|--registration-token-stdin")]
    [Description("Read the registration token from standard input, never from a command-line argument.")]
    public bool TokenStdin { get; init; }
}

public sealed class AddSettings : RegistrationSettings, IJsonSettings
{
    [CommandOption("--json")]
    [Description("Write clean JSON to standard output.")]
    public bool Json { get; init; }

    [CommandOption("--repo|--repository|--target")]
    [Description("Repository (owner/repo) or organization. Repeat it to add a runner for each one.")]
    public string[] Targets { get; init; } = [];

    [CommandOption("--count")]
    [Description("How many runners to add for each target, with numbered names (default: 1).")]
    public int Count { get; init; } = 1;
}

public sealed class DiscoverSettings : OutputSettings
{
    [CommandOption("--limit")]
    [Description("How many repositories to check, your own first, then those with the newest pushes (default: 200).")]
    public int Limit { get; init; } = 200;

    [CommandOption("--url|--github-url")]
    [Description("GitHub URL (defaults to https://github.com).")]
    public string GitHubUrl { get; init; } = "https://github.com";
}

public sealed class InitSettings : RegistrationSettings
{
    [CommandOption("--repo|--repository|--target")]
    [Description("Repository (owner/repo) or organization.")]
    public string? Target { get; init; }

    [CommandOption("--startup|--startup-mode")]
    [Description("Optional startup mode: background, or interactive on Windows.")]
    public string? Startup { get; init; }
}

public class RunnerIdSettings : OutputSettings
{
    [CommandArgument(0, "<runner>")]
    [Description("Configured runner id.")]
    public required string Runner { get; init; }
}

public sealed class RunnerPauseSettings : OutputSettings
{
    [CommandArgument(0, "[runner]")]
    [Description("Configured runner id.")]
    public string? Runner { get; init; }

    [CommandOption("--all")]
    [Description("Every runner that is not disabled; asks first.")]
    public bool All { get; init; }

    [CommandOption("-y|--yes")]
    [Description("With --all: do not ask; required when there is no interactive terminal.")]
    public bool Yes { get; init; }
}

public sealed class RunnerCancelSettings : RunnerIdSettings
{
    [CommandOption("-y|--yes")]
    [Description("Cancel without asking; required when there is no interactive terminal.")]
    public bool Yes { get; init; }
}

public sealed class RunnerRemoveSettings : RunnerIdSettings
{
    [CommandOption("--local-only")]
    [Description("Remove local configuration without contacting GitHub.")]
    public bool LocalOnly { get; init; }

    [CommandOption("--force")]
    [Description("Cancel an active job instead of waiting for it.")]
    public bool Force { get; init; }

    [CommandOption("--token-stdin|--removal-token-stdin")]
    [Description("Read a removal token from standard input.")]
    public bool TokenStdin { get; init; }
}

public sealed class HistoryRunSettings : HistorySettings
{
    [CommandArgument(0, "[run-id]")]
    [Description("GitHub workflow run ID; shows its jobs with their steps.")]
    public string? RunId { get; init; }
}

public class HistorySettings : OutputSettings
{
    [CommandOption("--limit")]
    [Description("Maximum newest matching runs (history: 50; stats: all by default).")]
    public int? Limit { get; init; }

    [CommandOption("--repo|--repository")]
    public string? Repository { get; init; }

    [CommandOption("--runner")]
    public string? Runner { get; init; }

    [CommandOption("--result")]
    public string? Result { get; init; }

    [CommandOption("--since")]
    public string? Since { get; init; }
}

public sealed class LogsSettings : OutputSettings
{
    [CommandArgument(0, "[run-id]")]
    [Description("GitHub workflow run ID (all matching jobs are shown).")]
    public string? RunId { get; init; }

    [CommandOption("--last-failed")]
    [Description("Show the latest failed job.")]
    public bool LastFailed { get; init; }

    [CommandOption("--full")]
    [Description("Show the whole log instead of the end of a failure.")]
    public bool Full { get; init; }

    [CommandOption("--search <TEXT>")]
    [Description("Show the lines of the whole log that contain this text, in any case.")]
    public string? Search { get; init; }
}

public sealed class RerunSettings : OutputSettings
{
    [CommandArgument(0, "<run-id>")]
    [Description("GitHub workflow run ID.")]
    public required string RunId { get; init; }
}

public sealed class StartupEnableSettings : GlobalSettings
{
    [CommandOption("--mode")]
    [Description("interactive or background.")]
    public string? Mode { get; init; }
}
