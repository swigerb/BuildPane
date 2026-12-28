using System.Runtime.InteropServices;
using BuildPane.Cli.Composition;
using BuildPane.Core.Abstractions;
using BuildPane.Core.Models;
using BuildPane.Runner.Builds;
using Spectre.Console;

namespace BuildPane.Cli.Commands;

public sealed class RunnerDiscoverCommand(CommandOutput outputService, IRepositoryDiscovery discovery, IConfigStore config, RunnerBatch batch) : BuildPaneCommand<DiscoverSettings>(outputService)
{
    protected override async Task<int> RunAsync(DiscoverSettings settings, CancellationToken cancellationToken)
    {
        if (settings.Limit < 1) throw new BuildPaneException("--limit must be positive.") { Code = ErrorCodes.InvalidArgument };
        if (!Uri.TryCreate(settings.GitHubUrl, UriKind.Absolute, out _)) throw new BuildPaneException("--url must be a URL such as https://github.com.") { Code = ErrorCodes.InvalidArgument };
        DiscoveryResult result = await discovery.FindAsync(settings.GitHubUrl, settings.Limit, cancellationToken);
        RunnerProfile[] runners = [.. (await config.LoadAsync(cancellationToken)).Runners.Where(runner => runner.Enabled && runner.Removing is null)];
        DiscoveredOutput[] found = [.. result.Repositories.Select(item => new DiscoveredOutput(item.Repository.ToString(), item.Visibility, item.CanAdminister, item.Use, item.Labels,
            [.. runners.Where(runner => BuildTargets.Serves(runner, item.Repository)).Select(runner => runner.Id)]))];
        if (settings.Json) Output.Json<IReadOnlyList<DiscoveredOutput>>(found);
        else if (found.Length == 0) Output.Line($"None of the {result.Checked} repositories checked use self-hosted runners.");
        else
            Output.Table(["Repository", "Visibility", "Self-hosted", "Labels", "Runners here"], found.Select(item => new string?[]
            {
                item.Repository, item.Visibility.ToString(), item.SelfHosted.ToString(), string.Join(", ", item.Labels),
                item.Runners.Count > 0 ? string.Join(", ", item.Runners) : item.CanAdminister ? "None" : "None (needs an administrator)",
            }));
        if (result.Problem is not null) Output.Failure(ErrorCodes.GitHub, result.Problem);
        if (result.More) Output.ErrorLine($"Only {result.Checked} repositories were checked, your own first, then those with the newest pushes. Use --limit to check more.");
        int exit = result.Problem is null ? 0 : 1;
        if (settings.Json) return exit;
        DiscoveredRepository[] open = [.. result.Repositories.Where((item, index) => item.CanAdminister && found[index].Runners.Count == 0)];
        if (open.Length == 0) return exit;
        if (!CommandHelpers.Interactive(Output))
        {
            Output.Line("Add a runner with 'buildpane runner add --repo <owner/repo>'.");
            return exit;
        }
        return await PickAsync(open, settings.GitHubUrl, cancellationToken) ? exit : 1;
    }

    private async Task<bool> PickAsync(DiscoveredRepository[] open, string gitHubUrl, CancellationToken cancellationToken)
    {
        var prompt = new MultiSelectionPrompt<DiscoveredRepository>().Title("Add a runner on this computer for:").NotRequired().PageSize(15)
            .InstructionsText("Space selects, Enter continues. Select nothing to leave everything as it is.")
            .UseConverter(item => Markup.Escape(item.Repository.Name + (item.Visibility == RepositoryVisibility.Public ? " (public)" : ""))).AddChoices(open);
        List<DiscoveredRepository> picked = await Output.Console.PromptAsync(prompt, cancellationToken);
        if (picked.Count == 0) return true;
        Dictionary<string, IReadOnlyList<string>> labels = picked.ToDictionary(item => item.Repository.Name, item => Custom(item.Labels), StringComparer.OrdinalIgnoreCase);
        string[] all = [.. labels.Values.SelectMany(value => value).Distinct(StringComparer.OrdinalIgnoreCase)];
        // A runner gets no jobs that ask for a label it does not have.
        bool add = all.Length > 0 && await Output.Console.ConfirmAsync(Markup.Escape($"Give each runner the labels its workflows ask for ({string.Join(", ", all.Select(label => CommandHelpers.Clean(label)))})?"), true, cancellationToken);
        var template = new AddRunnerRequest { Name = "", Scope = RunnerScope.Repository, Target = "", GitHubUrl = gitHubUrl };
        return await batch.AddAsync([.. picked.Select(item => (RunnerScope.Repository, item.Repository.Name))], 1, null, template, false,
            add ? target => labels[target] : null, cancellationToken);
    }

    /// <summary>Without the labels that GitHub assigns by itself, also those of other systems, which would send this computer the wrong jobs.</summary>
    internal static IReadOnlyList<string> Custom(IReadOnlyList<string> labels)
    {
        string[] assigned = [.. new[] { OSPlatform.Windows, OSPlatform.OSX, OSPlatform.Linux }.SelectMany(system => RunnerLabels.Effective([], system, Architecture.X64)), "ARM64", "ARM"];
        // They come from files that others can write and go to the runner's setup script, so anything unusual has to be typed.
        return [.. labels.Where(label => !assigned.Contains(label, StringComparer.OrdinalIgnoreCase) && label.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_' or '.'))];
    }
}

internal sealed record DiscoveredOutput(string Repository, RepositoryVisibility Visibility, bool CanAdminister, SelfHostedUse SelfHosted, IReadOnlyList<string> Labels, IReadOnlyList<string> Runners);
