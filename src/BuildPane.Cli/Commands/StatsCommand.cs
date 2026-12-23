using BuildPane.Cli.Composition;
using BuildPane.Core.Abstractions;
using BuildPane.Core.Models;
using Spectre.Console;

namespace BuildPane.Cli.Commands;

public sealed class StatsCommand(CommandOutput outputService, IRunHistoryStore history) : BuildPaneCommand<HistorySettings>(outputService)
{
    protected override async Task<int> RunAsync(HistorySettings settings, CancellationToken cancellationToken)
    {
        var summary = await history.SummarizeAsync(HistoryCommand.Query(settings), cancellationToken);
        if (settings.Json) Output.Json(summary);
        else
        {
            Output.Table(["Runs", "Succeeded", "Failed", "Other", "Average", "Minutes saved"], [new string?[] {
                summary.TotalRuns.ToString(), summary.Succeeded.ToString(), summary.Failed.ToString(), summary.Other.ToString(),
                CommandHelpers.Duration(summary.AverageDuration), summary.LinuxEquivalentMinutesSaved.ToString("0.##") }]);
            if (summary.Repositories.Count > 0)
            {
                Output.Table(["Repository", "Runs", "Succeeded", "Failed"], summary.Repositories.Select(repository =>
                    new string?[] { repository.Repository ?? "(unknown)", repository.TotalRuns.ToString(), repository.Succeeded.ToString(), repository.Failed.ToString() }));
                var chart = new BarChart().Width(60);
                foreach (var repository in summary.Repositories) chart.AddItem(repository.Repository ?? "(unknown)", repository.TotalRuns, Color.Cyan1);
                Output.Console.Write(chart);
            }
        }
        return 0;
    }
}
