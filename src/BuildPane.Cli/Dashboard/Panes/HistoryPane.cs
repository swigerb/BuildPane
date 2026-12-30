using BuildPane.Core.Models;
using Spectre.Console;
using Spectre.Console.Rendering;

namespace BuildPane.Cli.Dashboard.Panes;

internal static class HistoryPane
{
    public static IRenderable Render(DashboardSnapshot snapshot, DashboardViewState view, int height, int width = 80)
    {
        if (view.HistorySelection is not null) return Detail(snapshot, view, height);
        RunHistorySummary totals = snapshot.Totals;
        MinuteMultipliers multipliers = view.MinuteMultipliers;
        var lines = new List<PaneLine>
        {
            PaneLine.Text($" Runs {totals.TotalRuns}  Passed {totals.Succeeded}  Failed {totals.Failed}  Other {totals.Other}", Color.White, true),
            PaneLine.Text($" Runtime {Display.Duration(totals.TotalDuration)}  Billable {totals.BillableMinutesSaved} min  Est. saved {Display.Number(totals.LinuxEquivalentMinutesSaved)} min, {Display.Dollars(totals.DollarsSaved)}"),
            PaneLine.Text((totals.UnpricedRuns > 0 ? $" {totals.UnpricedRuns} older without a price " : "") + $" Multipliers: Linux {Display.Number(multipliers.Linux)}x  Windows {Display.Number(multipliers.Windows)}x  macOS {Display.Number(multipliers.MacOS)}x", Color.Grey),
        };
        if (width >= 100) lines.Add(PaneLine.Text($" Avg {Display.Duration(totals.AverageDuration)}  Estimates; public and skipped jobs count as 0.", Color.Grey));
        // The list of runs needs most of a low terminal; 'buildpane stats' has everything.
        if (height >= 9 && totals.SlowerJobs is [var slower, ..])
            lines.Add(Trend(" Slower: ", $"{slower.Repository} {slower.Job} {Display.Duration(slower.Before)} → {Display.Duration(slower.Now)}", totals.SlowerJobs.Count));
        if (height >= 9 && totals.FlakyJobs is [var flaky, ..])
            lines.Add(Trend(" Flaky: ", $"{flaky.Repository} {flaky.Job} on {flaky.FlakyCommits} of {Display.Count(flaky.Commits, "commit")}", totals.FlakyJobs.Count));
        int repositoryRows = Math.Max(0, Math.Min(2, height - 5 - lines.Count));
        foreach (RepositorySummary repository in totals.Repositories.Take(repositoryRows))
        {
            lines.Add(new(new Fragment($" {repository.Repository ?? "(unknown)"}: ", Color.Cyan1),
                new Fragment($"{repository.Succeeded}/{repository.TotalRuns} passed", Color.Cyan1),
                new Fragment($"  {Display.Duration(repository.TotalDuration)}  {repository.BillableMinutesSaved}m  est. {Display.Number(repository.LinuxEquivalentMinutesSaved)}m {Display.Dollars(repository.DollarsSaved)} ", Color.Grey, Right: true)));
        }
        int rows = Math.Max(1, height - 3 - lines.Count);
        int selected = view.HistoryIndexFor(snapshot);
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

    private static PaneLine Trend(string title, string text, int count) =>
        new(new Fragment(title, Color.Yellow), new Fragment(text), new Fragment(count > 1 ? $" +{count - 1} in 'stats' " : "", Color.Grey, Right: true));

    /// <summary>The part that scrolls: why the job failed, and then its steps.</summary>
    internal static IReadOnlyList<PaneLine> Body(JobExecution job)
    {
        List<PaneLine> lines = [];
        if (job.LogExcerpt is { } excerpt)
            foreach (string line in excerpt.Split('\n'))
                lines.Add(PaneLine.Text(" " + line.TrimEnd('\r'), line.Contains("error", StringComparison.OrdinalIgnoreCase) ? Color.Red : Color.Grey));
        else if (job.Result is not (JobResult.Succeeded or JobResult.SucceededWithIssues)) lines.Add(PaneLine.Text(" No log excerpt is available.", Color.Grey));
        if (job.Steps.Count == 0) { lines.Add(PaneLine.Text(" Steps were not recorded for this run.", Color.Grey)); return lines; }
        lines.Add(new(new Fragment($"  Steps ({job.Steps.Count})", Color.Grey, true), new Fragment("TIME  AVERAGE ", Color.Grey, true, true)));
        foreach (JobStep step in job.Steps)
        {
            string average = step.Average is { } usual ? Display.Duration(usual) : "-";
            lines.Add(new(new Fragment($" {Display.Step(step.Status, default)} ", Display.StepColor(step.Status)), new Fragment(step.Name),
                new Fragment($" {(Took(step) is { } took ? Display.Duration(took) : "-")}  {average,7} ", step.Slower == true ? Color.Yellow : Color.Grey, step.Slower == true, true)));
        }
        return lines;
    }

    private static TimeSpan? Took(JobStep step) => step.Status == StepStatus.Skipped ? null : step.CompletedAt - step.StartedAt;

    private static PaneContent Detail(DashboardSnapshot snapshot, DashboardViewState view, int height)
    {
        JobExecution? job = view.SelectedHistoryJob(snapshot);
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
            JobStep[] slower = detail.Steps.Where(step => step.Slower == true).ToArray();
            // The list can start below the visible part.
            if (slower.Length > 0) lines.Add(PaneLine.Text(" Slower than usual: " + string.Join(", ", slower.OrderByDescending(step => Took(step) - step.Average).Take(3).Select(step => step.Name)) + (slower.Length > 3 ? $" +{slower.Length - 3} more" : ""), Color.Yellow));
            lines.AddRange(Body(detail).Skip(view.HistoryOffset).Take(Math.Max(0, height - 3 - lines.Count)));
        }
        if (height >= 7) lines.Add(PaneLine.Text(" Esc back  ↑/↓ scroll  [L] full log  [X] rerun failed jobs", Color.Grey));
        return new PaneContent("Run details [H] close", lines, height);
    }
}
