using BuildPane.Cli.Composition;
using BuildPane.Cli.Dashboard.Panes;
using BuildPane.Runner.Provisioning;

namespace BuildPane.Cli.Commands;

public sealed class CleanCommand(CommandOutput outputService, RunnerCleaner cleaner) : BuildPaneCommand<CleanSettings>(outputService)
{
    protected override async Task<int> RunAsync(CleanSettings settings, CancellationToken cancellationToken)
    {
        CleanResult result = await cleaner.CleanAsync(new(settings.Runner, settings.OlderThan, settings.DiagOnly, settings.DryRun), cancellationToken);
        if (settings.Json) Output.Json(result);
        else
        {
            if (result.Removed.Count == 0 && result.Skipped.Count == 0) Output.Line("No cleanup entries found.");
            foreach (CleanItem item in result.Removed) Output.Line($"{(result.DryRun ? "Would remove" : "Removed")} {item.RunnerId}: {item.Path}");
            foreach (CleanItem item in result.Skipped) Output.Line($"Skipped {item.RunnerId}: {item.Path} ({item.Reason})");
            Output.Line($"{(result.DryRun ? "Would reclaim" : "Reclaimed")}: {Display.Capacity(result.ReclaimedBytes)}");
        }
        return result.HasFailures ? 1 : 0;
    }
}
