using BuildPane.Core.Models;
using Spectre.Console;
using Spectre.Console.Rendering;

namespace BuildPane.Cli.Dashboard.Panes;

internal static class HistoryPane
{
    public static IRenderable Render(DashboardSnapshot snapshot, int height, int width = 80, MinuteMultipliers? multipliers = null)
    {
        RunHistorySummary totals = snapshot.Totals;
        multipliers ??= new();
        var lines = new List<PaneLine>
        {
            PaneLine.Text($" Runs {totals.TotalRuns}  Passed {totals.Succeeded}  Failed {totals.Failed}  Other {totals.Other}", Color.White, true),
            PaneLine.Text($" Runtime {Display.Duration(totals.TotalDuration)}  Billable {totals.BillableMinutesSaved} min  Est. saved {Display.Number(totals.LinuxEquivalentMinutesSaved)} min"),
            PaneLine.Text($" Multipliers: Linux {Display.Number(multipliers.Linux)}x  Windows {Display.Number(multipliers.Windows)}x  macOS {Display.Number(multipliers.MacOS)}x", Color.Grey),
        };
        if (width >= 100) lines.Add(PaneLine.Text($" Avg {Display.Duration(totals.AverageDuration)}  Estimates; public and skipped jobs count as 0.", Color.Grey));
        foreach (RepositorySummary repository in totals.Repositories.Take(4))
        {
            lines.Add(new(new Fragment($" {repository.Repository ?? "(unknown)"}: ", Color.Cyan1),
                new Fragment($"{repository.Succeeded}/{repository.TotalRuns} passed", Color.Cyan1),
                new Fragment($"  {Display.Duration(repository.TotalDuration)}  {repository.BillableMinutesSaved}m  est. {Display.Number(repository.LinuxEquivalentMinutesSaved)}m ", Color.Grey, Right: true)));
        }
        foreach (JobExecution job in snapshot.RecentRuns.Take(8))
        {
            lines.Add(new(new Fragment($" {Display.Result(job.Result)} ", Display.ResultColor(job.Result)),
                new Fragment($"{job.Repository ?? job.RunnerId}  {job.JobName}  {Display.Duration(job.ElapsedAt(snapshot.CapturedAt))}")));
        }
        if (snapshot.RecentRuns.Count == 0)
        {
            lines.Add(PaneLine.Text(" No recent builds.", Color.Grey));
        }
        return new PaneContent("History & Stats [H] close", lines, height);
    }
}
