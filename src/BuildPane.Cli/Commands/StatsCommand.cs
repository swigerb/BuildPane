using BuildPane.Cli.Composition;
using BuildPane.Cli.Dashboard.Panes;
using BuildPane.Core.Abstractions;
using BuildPane.Core.Models;
using Spectre.Console;

namespace BuildPane.Cli.Commands;

public sealed class StatsCommand(CommandOutput outputService, IRunHistoryStore history) : BuildPaneCommand<HistorySettings>(outputService)
{
    protected override async Task<int> RunAsync(HistorySettings settings, CancellationToken cancellationToken)
    {
        var summary = await history.SummarizeAsync(HistoryCommand.Query(settings, int.MaxValue), cancellationToken);
        if (settings.Json) Output.Json(summary);
        else
        {
            Output.Table(["Runs", "Succeeded", "Failed", "Other", "Average", "Minutes saved"], [new string?[] {
                summary.TotalRuns.ToString(), summary.Succeeded.ToString(), summary.Failed.ToString(), summary.Other.ToString(),
                CommandHelpers.Duration(summary.AverageDuration), summary.LinuxEquivalentMinutesSaved.ToString("0.##") }]);
            if (summary.TotalRuns > 0)
            {
                Output.Line(settings.Limit is null ? "Run results (percent of all runs):" : "Run results (percent of selected runs):");
                var chart = new BarChart().Width(Math.Max(10, Math.Min(60, Output.Console.Profile.Width - 4)));
                chart.AddItem($"Succeeded ({Rate(summary.Succeeded, summary.TotalRuns)})", summary.Succeeded, Color.Green);
                chart.AddItem($"Failed ({Rate(summary.Failed, summary.TotalRuns)})", summary.Failed, Color.Red);
                chart.AddItem($"Other ({Rate(summary.Other, summary.TotalRuns)})", summary.Other, Color.Grey);
                Output.Console.Write(chart);
            }
            if (summary.Repositories.Count > 0)
            {
                Output.Table(["Repository", "Runs", "Succeeded", "Failed", "Average", "Minutes saved"], summary.Repositories.Select(repository =>
                    new string?[] { repository.Repository ?? "(unknown)", repository.TotalRuns.ToString(), repository.Succeeded.ToString(), repository.Failed.ToString(),
                        CommandHelpers.Duration(repository.AverageDuration), repository.LinuxEquivalentMinutesSaved.ToString("0.##") }));
                var chart = new BarChart().Width(Math.Max(10, Math.Min(60, Output.Console.Profile.Width - 4)));
                foreach (var repository in summary.Repositories) chart.AddItem(Markup.Escape(PaneContent.Clean(repository.Repository ?? "(unknown)")), repository.TotalRuns, Color.Cyan1);
                Output.Console.Write(chart);
            }
        }
        return 0;
    }

    private static string Rate(int count, int total) => FormattableString.Invariant($"{100d * count / total:0.0}%");
}
