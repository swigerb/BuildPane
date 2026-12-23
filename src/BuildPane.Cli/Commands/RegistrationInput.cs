using BuildPane.Cli.Composition;
using BuildPane.Core.Abstractions;
using BuildPane.Core.Models;
using Spectre.Console;

namespace BuildPane.Cli.Commands;

internal static class RegistrationInput
{
    internal static async Task<SecretValue?> TokenAsync(CommandOutput output, bool stdin, CancellationToken cancellationToken)
    {
        if (stdin)
        {
            if (!output.InputRedirected) throw new BuildPaneException("Token input must be redirected to standard input.");
            string value = await output.Input.ReadToEndAsync(cancellationToken);
            return new SecretValue(value.Trim());
        }
        return null;
    }

    internal static async Task<AddRunnerRequest> RequestAsync(CommandOutput output, AddSettings settings, IGitHubClient github, bool wizard, CancellationToken cancellationToken)
    {
        bool interactive = CommandHelpers.Interactive(output);
        string? target = settings.Organization ?? settings.Target;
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
            : target is not null ? target.Split('/')[^1] : throw new BuildPaneException("A runner name or target is required."));
        target = CommandHelpers.Required(target, "A repository (owner/repo) or organization is required. Use --repo or --org.");
        if (scope == RunnerScope.Repository)
        {
            var visibility = await github.GetVisibilityAsync(target, settings.GitHubUrl, cancellationToken);
            if (visibility == RepositoryVisibility.Public)
            {
                const string warning = "SECURITY WARNING: public repositories let anyone who can open a pull request execute workflows on this machine with your permissions. Use a dedicated, isolated machine.";
                if (!settings.AllowPublic)
                {
                    if (!interactive) throw new BuildPaneException(warning + " Pass --allow-public to explicitly confirm.");
                    if (!await output.Console.ConfirmAsync(warning + " Continue?", false, cancellationToken))
                        throw new BuildPaneException("Public repository registration was not confirmed.");
                }
                else output.ErrorLine(warning);
            }
        }
        bool ephemeral = settings.Ephemeral;
        if (wizard && interactive && !ephemeral)
            ephemeral = await output.Console.ConfirmAsync("Recycle this runner after one job (ephemeral)? Unattended recycling requires authenticated gh.", false, cancellationToken);
        if (ephemeral && !interactive) output.ErrorLine("Ephemeral runners require authenticated gh for unattended recycling.");
        SecretValue? token = await TokenAsync(output, settings.TokenStdin, cancellationToken);
        if (token is null && wizard && interactive && !settings.TokenStdin &&
            await output.Console.ConfirmAsync("Enter a registration token manually? Otherwise authenticated gh is used.", false, cancellationToken))
        {
            var prompt = new TextPrompt<string>("Registration token:").Secret();
            token = new SecretValue(await output.Console.PromptAsync(prompt, cancellationToken));
        }
        return new()
        {
            Name = name, Scope = scope, Target = target, GitHubUrl = settings.GitHubUrl,
            Labels = settings.Labels?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) ?? [],
            RunnerGroup = settings.Group, InstallDirectory = settings.Directory, WorkDirectory = settings.WorkDirectory,
            Ephemeral = ephemeral, Replace = settings.Replace, RegistrationToken = token,
        };
    }
}
