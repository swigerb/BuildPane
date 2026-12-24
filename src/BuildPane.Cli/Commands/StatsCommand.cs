using System.Text.Json;
using System.Text.Json.Nodes;
using BuildPane.Cli.Composition;
using BuildPane.Cli.Dashboard.Panes;
using BuildPane.Core.Abstractions;
using BuildPane.Core.Models;
using Spectre.Console;

namespace BuildPane.Cli.Commands;

public sealed class StatsCommand(CommandOutput outputService, IRunHistoryStore history, IConfigStore? config = null) : BuildPaneCommand<HistorySettings>(outputService)
{
    protected override async Task<int> RunAsync(HistorySettings settings, CancellationToken cancellationToken)
    {
        var summary = await history.SummarizeAsync(HistoryCommand.Query(settings, int.MaxValue), cancellationToken);
        MinuteMultipliers? multipliers = null;
        try { multipliers = config is null ? new() : (await config.LoadAsync(cancellationToken)).Settings.MinuteMultipliers; }
        catch (ConfigException) { multipliers = null; }
        if (settings.Json)
        {
            JsonObject json = JsonSerializer.SerializeToNode(summary, CliJsonContext.Default.RunHistorySummary)!.AsObject();
            json["minuteMultipliers"] = multipliers is null ? null : JsonSerializer.SerializeToNode(multipliers, CliJsonContext.Default.MinuteMultipliers);
            Output.Json(json);
        }
        else
        {
            Output.Table(["Runs", "Succeeded", "Failed", "Other", "Average"], [new string?[] {
                summary.TotalRuns.ToString(), summary.Succeeded.ToString(), summary.Failed.ToString(), summary.Other.ToString(),
                CommandHelpers.Duration(summary.AverageDuration) }]);
            Output.Table(["Wall-clock runtime", "Billable minutes", "Est. minutes saved"], [new string?[] {
                Display.Duration(summary.TotalDuration), summary.BillableMinutesSaved.ToString(), Display.Number(summary.LinuxEquivalentMinutesSaved) }]);
            Output.Line(multipliers is null ? "Multipliers: unavailable (configuration could not be read)."
                : $"Multipliers: Linux {Display.Number(multipliers.Linux)}x  Windows {Display.Number(multipliers.Windows)}x  macOS {Display.Number(multipliers.MacOS)}x");
            Output.Line("Estimates: rounded up per job; saved minutes use the OS multiplier.");
            Output.Line("Public and skipped jobs count as 0.");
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
                Output.Table(["Repository", "Runs", "Succeeded", "Failed", "Average"], summary.Repositories.Select(repository =>
                    new string?[] { repository.Repository ?? "(unknown)", repository.TotalRuns.ToString(), repository.Succeeded.ToString(), repository.Failed.ToString(),
                        CommandHelpers.Duration(repository.AverageDuration) }));
                Output.Table(["Repository", "Wall-clock runtime", "Billable minutes", "Est. minutes saved"], summary.Repositories.Select(repository =>
                    new string?[] { repository.Repository ?? "(unknown)", Display.Duration(repository.TotalDuration), repository.BillableMinutesSaved.ToString(),
                        Display.Number(repository.LinuxEquivalentMinutesSaved) }));
                var chart = new BarChart().Width(Math.Max(10, Math.Min(60, Output.Console.Profile.Width - 4)));
                foreach (var repository in summary.Repositories) chart.AddItem(Markup.Escape(PaneContent.Clean(repository.Repository ?? "(unknown)")), repository.TotalRuns, Color.Cyan1);
                Output.Console.Write(chart);
            }
        }
        return 0;
    }

    private static string Rate(int count, int total) => FormattableString.Invariant($"{100d * count / total:0.0}%");
}
