using System.ComponentModel;
using System.Text.RegularExpressions;
using BuildPane.Cli.Composition;
using BuildPane.Core.Abstractions;
using BuildPane.Core.Models;

namespace BuildPane.Cli.Commands;

/// <summary>Adds several runners. One that fails does not stop or undo the others.</summary>
public sealed class RunnerBatch(CommandOutput output, IRunnerManager manager, IGitHubClient github, IConfigStore config, ISupervisorLock supervisorLock)
{
    internal const int MaxCount = 50;

    /// <param name="template">Everything but the name, scope and target.</param>
    /// <param name="labels">Labels that only this target's runners get.</param>
    /// <returns>Whether every runner was added.</returns>
    internal async Task<bool> AddAsync(IReadOnlyList<(RunnerScope Scope, string Target)> targets, int count, string? name, AddRunnerRequest template, bool allowPublic,
        Func<string, IReadOnlyList<string>>? labels, CancellationToken cancellationToken)
    {
        List<FailedRunner> failed = [];
        List<(RunnerScope Scope, string Target)> accepted = [];
        // All questions come first, because the downloads after them can take a while.
        foreach ((RunnerScope Scope, string Target) target in targets)
        {
            try
            {
                if (targets.Count > 1) output.ErrorLine($"{target.Target}:");
                await RegistrationInput.ConfirmAsync(output, target.Scope, target.Target, template.GitHubUrl, allowPublic, github, cancellationToken);
                accepted.Add(target);
            }
            catch (BuildPaneException error)
            {
                failed.Add(new(null, target.Target, error.Code, error.Message));
                output.ErrorLine($"Not added to {target.Target}: {error.Message}");
            }
        }

        HashSet<string> used = new((await config.LoadAsync(cancellationToken)).Runners.Select(runner => runner.Id), StringComparer.Ordinal);
        List<AddRunnerRequest> requests = [];
        foreach ((RunnerScope scope, string target) in accepted)
        {
            IReadOnlyList<string> own = labels?.Invoke(target) ?? [];
            foreach (string free in Names(target, targets.Count > 1, count, name, used))
                requests.Add(template with { Name = free, Scope = scope, Target = target, Labels = [.. template.Labels.Concat(own).Distinct(StringComparer.OrdinalIgnoreCase)] });
        }

        List<ProvisioningResult> added = [];
        foreach (AddRunnerRequest request in requests)
        {
            try
            {
                ProvisioningResult result = await RegistrationInput.ProgressAsync(output, progress => manager.AddAsync(request, progress, cancellationToken));
                added.Add(result);
                output.Line($"Added {result.Profile.Name} ({result.Profile.Id}) for {result.Profile.Target}, runner {result.RunnerVersion}.");
                if (result.Hooks.Message is not null) output.ErrorLine(result.Hooks.Message);
            }
            catch (Exception error) when (error is BuildPaneException or IOException or UnauthorizedAccessException or HttpRequestException or TimeoutException or Win32Exception ||
                error is OperationCanceledException && !cancellationToken.IsCancellationRequested)
            {
                failed.Add(new(request.Name, request.Target, (error as BuildPaneException)?.Code ?? ErrorCodes.Failed, error.Message));
                output.ErrorLine($"Could not add {request.Name} for {request.Target}: {error.Message}");
            }
        }
        int wanted = targets.Count * count;
        string summary = $"{added.Count} of {wanted} runners added.";
        if (output.JsonMode)
        {
            output.Json(new AddOutput([.. added.Select(AddedRunner.From)], failed));
            if (failed.Count > 0) output.Failure(added.Count > 0 ? ErrorCodes.Partial : failed[0].Code, summary);
            return failed.Count == 0;
        }
        output.Line(summary);
        if (added.Count == 0) return false;
        SupervisorHint(output, supervisorLock, added.Count == 1 ? "runner" : "runners");
        // Runners with the same labels need the same line.
        foreach (IGrouping<string, RunnerProfile> group in added.Select(result => result.Profile).GroupBy(runner => string.Join(',', runner.Labels), StringComparer.OrdinalIgnoreCase))
        {
            if (targets.Count > 1) output.Line($"For {string.Join(", ", group.Select(runner => runner.Target).Distinct(StringComparer.OrdinalIgnoreCase))}:");
            RegistrationInput.WorkflowHint(output, group.First());
        }
        return failed.Count == 0;
    }

    internal static void SupervisorHint(CommandOutput output, ISupervisorLock supervisorLock, string runners)
    {
        if (supervisorLock.FollowsConfiguration()) output.Line($"BuildPane is already running and starts the new {runners} within a few seconds.");
        else if (supervisorLock.IsHeld()) output.Line($"An older version of BuildPane is still running. Restart BuildPane to start the new {runners}.");
    }

    /// <summary>
    /// <c>api</c>, or <c>api-1</c>, <c>api-2</c> and so on for several. Taken numbers are skipped, so repeating a command adds more runners.
    /// </summary>
    /// <param name="used">Ids that are taken; the new ones are added.</param>
    internal static IReadOnlyList<string> Names(string target, bool severalTargets, int count, string? name, HashSet<string> used)
    {
        string repository = target.Split('/')[^1];
        string start = name is null ? repository : severalTargets ? $"{name}-{repository}" : name;
        // Two owners can have a repository of the same name.
        if (count == 1 && name is null && used.Contains(Id(start)) && !used.Contains(Id(target))) start = target.Replace('/', '-');
        if (count == 1 && used.Add(Id(start))) return [start];
        List<string> names = [];
        for (int number = 1; names.Count < count; number++)
            if (used.Add(Id($"{start}-{number}"))) names.Add($"{start}-{number}");
        return names;
    }

    /// <summary>As <see cref="IRunnerManager"/> derives it.</summary>
    private static string Id(string name) => Regex.Replace(name.ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');
}
