using BuildPane.Core.Models;
using Spectre.Console;
using Spectre.Console.Rendering;

namespace BuildPane.Cli.Dashboard.Panes;

internal static class HistoryPane
{
    public static IRenderable Render(DashboardSnapshot snapshot, DashboardViewState view, int height)
    {
        if (view.HistorySelection is not null) return Detail(snapshot, view, height);
        RunHistorySummary totals = snapshot.Totals;
        var lines = new List<PaneLine>
        {
            PaneLine.Text($" Runs {totals.TotalRuns}  Passed {totals.Succeeded}  Failed {totals.Failed}  Other {totals.Other}", Color.White, true),
            PaneLine.Text($" Avg {Display.Duration(totals.AverageDuration)}  Minutes saved {Display.Number(totals.LinuxEquivalentMinutesSaved)}"),
        };
        int repositoryRows = Math.Max(0, Math.Min(2, height - 7));
        foreach (RepositorySummary repository in totals.Repositories.Take(repositoryRows))
        {
            lines.Add(PaneLine.Text($" {repository.Repository ?? "(unknown)"}: {repository.Succeeded}/{repository.TotalRuns} passed  {new string('#', Math.Clamp(repository.TotalRuns, 0, 20))}", Color.Cyan1));
        }
        int rows = Math.Max(1, height - 3 - lines.Count);
        int selected = Math.Clamp(view.HistoryIndex, 0, Math.Max(0, snapshot.RecentRuns.Count - 1));
        int start = Math.Max(0, Math.Min(selected - rows / 2, snapshot.RecentRuns.Count - rows));
        for (int index = start; index < Math.Min(snapshot.RecentRuns.Count, start + rows); index++)
        {
            JobExecution job = snapshot.RecentRuns[index];
            lines.Add(new(new Fragment(index == selected ? ">" : " ", Color.Cyan1),
                new Fragment($"{Display.Result(job.Result)} ", Display.ResultColor(job.Result)),
                new Fragment($"{job.Repository ?? job.RunnerId}  {job.JobName}  {Display.Duration(job.ElapsedAt(snapshot.CapturedAt))}")));
        }
        if (snapshot.RecentRuns.Count == 0)
        {
            lines.Add(PaneLine.Text(" No recent builds.", Color.Grey));
        }
        if (height >= 7) lines.Add(PaneLine.Text(" ↑/↓ select  Enter details  Esc close", Color.Grey));
        return new PaneContent("History & Stats [H] close", lines, height);
    }

    private static PaneContent Detail(DashboardSnapshot snapshot, DashboardViewState view, int height)
    {
        JobExecution? selected = snapshot.RecentRuns.FirstOrDefault(job => job.Id == view.HistorySelection);
        JobExecution? job = view.HistoryDetail ?? selected;
        var lines = new List<PaneLine>();
        if (job is not null)
            lines.Add(PaneLine.Text($" {job.RunId?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "unknown"}  {job.JobName}  {job.Result}", Color.White, true));
        if (view.HistoryLoading) lines.Add(PaneLine.Text(" Loading run details...", Color.Grey));
        if (view.HistoryError is not null) lines.Add(PaneLine.Text(" " + view.HistoryError, Color.Red));
        if (view.HistoryConfirm)
            lines.Add(PaneLine.Text(" Rerun failed jobs? [Y] Yes  [N/Esc] Cancel", Color.Yellow));
        else if (view.HistoryAction is not null) lines.Add(PaneLine.Text(" " + view.HistoryAction, Color.Yellow));
        if (view.HistoryDetail is { } detail)
        {
            if (detail.FailingStep is not null) lines.Add(PaneLine.Text(" Failing step: " + detail.FailingStep, Color.Red));
            else if (detail.Result is not (JobResult.Succeeded or JobResult.SucceededWithIssues)) lines.Add(PaneLine.Text(" Failing step: unknown", Color.Grey));
            if (detail.LogExcerpt is { } excerpt)
            {
                int remaining = Math.Max(0, height - 3 - lines.Count);
                string[] excerptLines = excerpt.Split('\n');
                foreach (string line in excerptLines.Skip(view.HistoryOffset).Take(remaining))
                    lines.Add(PaneLine.Text(" " + line.TrimEnd('\r'), line.Contains("error", StringComparison.OrdinalIgnoreCase) ? Color.Red : Color.Grey));
            }
            else lines.Add(PaneLine.Text(" No log excerpt is available.", Color.Grey));
        }
        if (height >= 7) lines.Add(PaneLine.Text(" Esc back  ↑/↓ scroll  [X] rerun failed jobs", Color.Grey));
        return new PaneContent("Run details [H] close", lines, height);
    }
}
