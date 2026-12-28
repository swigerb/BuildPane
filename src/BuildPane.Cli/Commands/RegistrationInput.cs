using System.Text.RegularExpressions;
using BuildPane.Cli.Composition;
using BuildPane.Cli.Dashboard.Panes;
using BuildPane.Core.Abstractions;
using BuildPane.Core.Models;
using Spectre.Console;

namespace BuildPane.Cli.Commands;

internal static class RegistrationInput
{
    private const string PublicWarning = "SECURITY WARNING: public repositories let anyone who can open a pull request execute workflows on this machine with your permissions. Use a dedicated, isolated machine.";
    private const string OrganizationWarning = "Organization registration can receive jobs from repositories in that organization. Use only organizations you trust.";

    /// <summary>For a runner that is registered already, so there is nothing to confirm.</summary>
    internal static async Task WarnAsync(CommandOutput output, RegistrationTarget registration, IGitHubClient github, CancellationToken cancellationToken)
    {
        if (registration.Scope == RunnerScope.Organization) output.ErrorLine(OrganizationWarning);
        else if (await github.GetVisibilityAsync(registration.Target, registration.GitHubUrl, cancellationToken) == RepositoryVisibility.Public) output.ErrorLine(PublicWarning);
    }

    internal static void WorkflowHint(CommandOutput output, RunnerProfile runner)
    {
        if (output.JsonMode) return;
        string labels = string.Join(", ", RunnerLabels.Effective(runner.Labels).Select(Quote));
        if (runner.RunnerGroup is { } group)
        {
            output.Writer.WriteLine("runs-on:");
            output.Writer.WriteLine($"  group: {Quote(group)}");
            output.Writer.WriteLine($"  labels: [{labels}]");
        }
        else output.Writer.WriteLine($"runs-on: [{labels}]");
    }

    private static string Quote(string value)
    {
        string safe = PaneContent.Clean(value);
        if (Regex.IsMatch(safe, @"\A[A-Za-z_][A-Za-z0-9_-]*\z", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking) &&
            safe.ToLowerInvariant() is not ("null" or "true" or "false" or "yes" or "no" or "on" or "off" or "y" or "n"))
            return safe;
        return "'" + safe.Replace("'", "''", StringComparison.Ordinal) + "'";
    }

    internal static async Task<SecretValue?> TokenAsync(CommandOutput output, bool stdin, CancellationToken cancellationToken, string kind = "Registration")
    {
        if (stdin)
        {
            if (!output.InputRedirected) throw new BuildPaneException("Token input must be redirected to standard input.") { Code = ErrorCodes.InvalidArgument };
            string value = await output.Input.ReadToEndAsync(cancellationToken);
            if (string.IsNullOrWhiteSpace(value)) throw new BuildPaneException($"{kind} token from standard input is empty.");
            return new SecretValue(value.Trim());
        }
        return null;
    }

    internal static async Task<AddRunnerRequest> RequestAsync(CommandOutput output, RegistrationSettings settings, string? target, IGitHubClient github, IAppPaths paths, IConfigStore config, bool wizard, CancellationToken cancellationToken)
    {
        SecretValue? token = await TokenAsync(output, settings.TokenStdin, cancellationToken);
        bool interactive = CommandHelpers.Interactive(output);
        target = settings.Organization ?? target;
        RunnerScope scope = settings.Organization is not null ? RunnerScope.Organization
            : CommandHelpers.Parse(settings.Scope, RunnerScope.Repository);
        if (wizard && interactive)
        {
            output.Line("BuildPane setup");
            if (target is null)
            {
                bool organization = await output.Console.ConfirmAsync("Register with an organization instead of a repository?", false, cancellationToken);
                scope = organization ? RunnerScope.Organization : RunnerScope.Repository;
                target = await output.Console.AskAsync<string>(organization ? "Organization:" : "Repository (owner/repo):", cancellationToken);
            }
        }
        string name = settings.Name ?? (wizard && interactive ? await output.Console.AskAsync<string>("Runner name:", cancellationToken)
            : target is not null ? target.Split('/')[^1] : throw new BuildPaneException("A runner name or target is required. Use --repo or --org, and --name for another name than the target's.") { Code = ErrorCodes.InputRequired });
        target = CommandHelpers.Required(target, "A repository (owner/repo) or organization is required. Use --repo or --org.");
        string? directory = await DirectoryAsync(output, settings.Directory, name, paths, config, wizard, interactive, cancellationToken);
        await ConfirmAsync(output, scope, target, settings.GitHubUrl, settings.AllowPublic, github, cancellationToken);
        bool ephemeral = settings.Ephemeral;
        if (wizard && interactive && !ephemeral)
            ephemeral = await output.Console.ConfirmAsync("Recycle this runner after one job (ephemeral)? Unattended recycling requires authenticated gh.", false, cancellationToken);
        if (ephemeral && !interactive) output.ErrorLine("Ephemeral runners require authenticated gh for unattended recycling.");
        string? labels = settings.Labels;
        if (wizard && interactive && labels is null)
            labels = await output.Console.PromptAsync(new TextPrompt<string>("Runner labels (comma-separated, optional):").AllowEmpty(), cancellationToken);
        if (token is null && interactive) token = await AskTokenAsync(output, cancellationToken);
        return new()
        {
            Name = name, Scope = scope, Target = target, GitHubUrl = settings.GitHubUrl,
            Labels = Labels(labels),
            RunnerGroup = settings.Group, InstallDirectory = directory, WorkDirectory = settings.WorkDirectory,
            Ephemeral = ephemeral, Replace = settings.Replace, RegistrationToken = token,
        };
    }

    /// <summary>Warns about who can run code on this machine. Fails when a public repository is not accepted.</summary>
    internal static async Task ConfirmAsync(CommandOutput output, RunnerScope scope, string target, string gitHubUrl, bool allowPublic, IGitHubClient github, CancellationToken cancellationToken)
    {
        if (scope == RunnerScope.Organization) { output.ErrorLine(OrganizationWarning); return; }
        RepositoryVisibility visibility = await github.GetVisibilityAsync(target, gitHubUrl, cancellationToken);
        if (visibility == RepositoryVisibility.Unknown)
            output.ErrorLine("Repository visibility is unknown. Use a private repository you trust; public repositories can execute untrusted code on this machine.");
        if (visibility != RepositoryVisibility.Public) return;
        if (allowPublic) { output.ErrorLine(PublicWarning); return; }
        if (!CommandHelpers.Interactive(output)) throw new BuildPaneException(PublicWarning + " Pass --allow-public to explicitly confirm.") { Code = ErrorCodes.InputRequired };
        if (!await output.Console.ConfirmAsync(PublicWarning + " Continue?", false, cancellationToken))
            throw new BuildPaneException("Public repository registration was not confirmed.");
    }

    internal static async Task<SecretValue?> AskTokenAsync(CommandOutput output, CancellationToken cancellationToken)
    {
        if (!await output.Console.ConfirmAsync("Enter a registration token manually? Otherwise authenticated gh is used.", false, cancellationToken)) return null;
        return new SecretValue(await output.Console.PromptAsync(new TextPrompt<string>("Registration token:").Secret(), cancellationToken));
    }

    internal static string[] Labels(string? text) => text?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) ?? [];

    private static async Task<string?> DirectoryAsync(CommandOutput output, string? directory, string name, IAppPaths paths, IConfigStore config, bool wizard, bool interactive, CancellationToken cancellationToken)
    {
        bool explicitDirectory = directory is not null;
        if (directory is not null) directory = Path.GetFullPath(directory);
        else
        {
            var configuration = await config.LoadAsync(cancellationToken);
            string id = Regex.Replace(name.ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');
            directory = Path.Combine(configuration.Settings.RunnersDirectory ?? paths.RunnersDirectory, id);
        }
        while (directory.Any(char.IsWhiteSpace))
        {
            string message = "Runner installation paths cannot contain whitespace: " + directory + ". Pass another one with --directory.";
            if (!wizard || !interactive) throw new BuildPaneException(message) { Code = ErrorCodes.InputRequired };
            output.ErrorLine(message);
            explicitDirectory = true;
            directory = Path.GetFullPath(await output.Console.AskAsync<string>("Runner installation directory without whitespace:", cancellationToken));
        }
        return explicitDirectory ? directory : null;
    }

    internal static async Task<T> ProgressAsync<T>(CommandOutput output, Func<IProgress<ProvisioningProgress>, Task<T>> operation)
    {
        if (!CommandHelpers.Interactive(output))
        {
            ProvisioningStage? last = null;
            int lastPercent = -1;
            return await operation(new Reporter(value =>
            {
                if (value.Stage == ProvisioningStage.Downloading && value.Download is { } download)
                {
                    int percent = download.TotalBytes is > 0 ? (int)Math.Clamp(download.BytesReceived * 100 / download.TotalBytes.Value, 0, 100) : -1;
                    if (percent >= 0 && percent / 10 == lastPercent / 10) return;
                    if (percent >= 0) lastPercent = percent;
                    output.Line(download.TotalBytes is { } total ? $"Downloading: {download.BytesReceived}/{total} bytes" : $"Downloading: {download.BytesReceived} bytes");
                }
                else if (last != value.Stage)
                {
                    last = value.Stage;
                    output.Line(value.Stage switch
                    {
                        ProvisioningStage.ResolvingRelease => "Resolving runner release...",
                        ProvisioningStage.Downloading => "Downloading runner...",
                        ProvisioningStage.Verifying => "Verifying runner archive...",
                        ProvisioningStage.Extracting => "Extracting runner...",
                        ProvisioningStage.Registering => "Registering runner...",
                        ProvisioningStage.InstallingHooks => "Installing hooks...",
                        ProvisioningStage.SavingConfiguration => "Saving configuration...",
                        _ => value.Stage.ToString(),
                    });
                }
            }));
        }
        return await output.Console.Progress().AutoClear(false).Columns(new TaskDescriptionColumn(), new ProgressBarColumn(), new PercentageColumn()).StartAsync(async context =>
        {
            ProgressTask task = context.AddTask("Preparing runner");
            task.IsIndeterminate();
            var result = await operation(new Reporter(value =>
            {
                task.Description(value.Stage switch
                {
                    ProvisioningStage.ResolvingRelease => "Resolving runner release",
                    ProvisioningStage.Downloading => "Downloading runner",
                    ProvisioningStage.Verifying => "Verifying runner archive",
                    ProvisioningStage.Extracting => "Extracting runner",
                    ProvisioningStage.Registering => "Registering runner",
                    ProvisioningStage.InstallingHooks => "Installing hooks",
                    ProvisioningStage.SavingConfiguration => "Saving configuration",
                    _ => value.Stage.ToString(),
                });
                if (value.Download is { TotalBytes: > 0 } download)
                {
                    task.IsIndeterminate(false);
                    task.MaxValue(download.TotalBytes.Value);
                    task.Value(download.BytesReceived);
                }
                if (value.Stage != ProvisioningStage.Downloading) task.IsIndeterminate();
            }));
            task.IsIndeterminate(false);
            task.Value(task.MaxValue);
            return result;
        });
    }

    private sealed class Reporter(Action<ProvisioningProgress> report) : IProgress<ProvisioningProgress>
    {
        public void Report(ProvisioningProgress value) => report(value);
    }
}
