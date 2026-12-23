using BuildPane.Core.Models;
using Spectre.Console;
using Spectre.Console.Rendering;

namespace BuildPane.Cli.Dashboard.Panes;

internal static class HistoryPane
{
    public static IRenderable Render(DashboardSnapshot snapshot, int height)
    {
        RunHistorySummary totals = snapshot.Totals;
        var lines = new List<PaneLine>
        {
            PaneLine.Text($" Runs {totals.TotalRuns}  Passed {totals.Succeeded}  Failed {totals.Failed}  Other {totals.Other}", Color.White, true),
            PaneLine.Text($" Avg {Display.Duration(totals.AverageDuration)}  Minutes saved {Display.Number(totals.LinuxEquivalentMinutesSaved)}"),
        };
        foreach (RepositorySummary repository in totals.Repositories.Take(4))
        {
            lines.Add(PaneLine.Text($" {repository.Repository ?? "(unknown)"}: {repository.Succeeded}/{repository.TotalRuns} passed  {new string('#', Math.Clamp(repository.TotalRuns, 0, 20))}", Color.Cyan1));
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
