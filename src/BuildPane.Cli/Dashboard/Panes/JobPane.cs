using BuildPane.Core.Models;
using Spectre.Console;
using Spectre.Console.Rendering;

namespace BuildPane.Cli.Dashboard.Panes;

internal static class JobPane
{
    public static IRenderable Render(DashboardSnapshot snapshot, DashboardViewState view, int height, bool narrow, int width = 80)
    {
        RunnerState? runner = view.FocusedRunner(snapshot);
        var lines = new List<PaneLine>();
        int available = Math.Max(0, height - (height >= 3 ? 2 : 1));
        if (runner is null)
        {
            lines.Add(PaneLine.Text(" Listening for Jobs", Color.Lime, true));
            lines.Add(PaneLine.Text(" No runners configured."));
            lines.Add(PaneLine.Text(" Add a runner with buildpane init."));
        }
        else
        {
            if (!narrow)
            {
                lines.Add(new(new Fragment(" Runner ", Color.Grey), new Fragment(runner.Name, Color.White, true),
                    new Fragment($"  {Display.Status(runner.Status)}", Display.StatusColor(runner.Status))));
            }
            if (runner.CurrentJob is { } job)
            {
                string owner = narrow && snapshot.Runners.Count > 1 ? view.FocusedRunnerId == runner.RunnerId ? $"  [{runner.Name}]" : $"  {runner.Name}" : "";
                lines.Add(PaneLine.Text($" {job.Repository ?? runner.Target}  /  {job.Workflow ?? "-"}{owner}"));
                TimeSpan elapsed = job.ElapsedAt(snapshot.CapturedAt);
                TimeSpan? average = Display.JobAverage(job, snapshot.RecentRuns);
                int paneWidth = narrow ? width : (int)Math.Round(width * 0.6);
                int contentWidth = Math.Max(0, paneWidth - (height >= 3 && paneWidth >= 3 ? 2 : 0));
                string prefix = " Job: ";
                string elapsedText = $"  |  {Display.Duration(elapsed)}";
                string averageText = average is { } known ? $" / ~{Display.Duration(known)} avg" : "";
                string runText = job.RunNumber is > 0 ? $"  #{job.RunNumber.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)}" : "";
                int fixedWidth = PaneContent.Cells(prefix + elapsedText + runText);
                const int minimumNameCells = 8;
                if (fixedWidth + PaneContent.Cells(averageText) + minimumNameCells > contentWidth) averageText = "";
                int nameBudget = Math.Max(0, contentWidth - fixedWidth - PaneContent.Cells(averageText));
                string jobName = PaneContent.Shorten(job.JobName, nameBudget);
                var timing = new List<Fragment> { new(prefix, Color.White, true), new(jobName, Color.White, true),
                    new(elapsedText, averageText.Length > 0 && average is { } expected && elapsed > expected + TimeSpan.FromTicks(expected.Ticks / 2) ? Color.Yellow : Color.White, true) };
                if (averageText.Length > 0) timing.Add(new Fragment(averageText, Color.Grey));
                if (runText.Length > 0)
                {
                    timing.Add(new Fragment(runText, Color.Cyan1, Link: Display.RunLink(job)));
                }
                lines.Add(new(timing.ToArray()));
                if (narrow || width < 120)
                {
                    lines.Add(PaneLine.Text($" {job.Branch ?? "-"} @ {Display.Sha(job.CommitSha)}  |  by {job.Actor ?? "-"}", Color.Grey));
                }
                else
                {
                    lines.Add(PaneLine.Text($" Branch: {job.Branch ?? "-"}  |  SHA: {Display.Sha(job.CommitSha)}  |  Actor: {job.Actor ?? "-"}"));
                }
                if (runner.Message is not null && available - lines.Count > 3)
                {
                    lines.Add(PaneLine.Text($" {runner.Message}", Color.Yellow));
                }
                int stepRoom = Math.Max(0, available - lines.Count);
                if (stepRoom > 1)
                {
                    int active = -1;
                    for (int i = 0; i < job.Steps.Count; i++)
                    {
                        if (job.Steps[i].Status == StepStatus.Running)
                        {
                            active = i;
                            break;
                        }
                    }
                    if (active < 0)
                    {
                        active = job.Steps.Count - 1;
                    }
                    int progress = active >= 0 && job.Steps[active].Status == StepStatus.Running ? active + 1
                        : job.Steps.Count(step => step.Status is StepStatus.Succeeded or StepStatus.Failed or StepStatus.Canceled or StepStatus.Skipped);
                    bool hidden = job.Steps.Count > stepRoom - 1;
                    int shown = hidden ? Math.Max(1, stepRoom - 1) : job.Steps.Count;
                    int first = hidden ? Math.Max(0, active - shown + (active + 1 < job.Steps.Count ? 2 : 1)) : 0;
                    if (first + shown > job.Steps.Count)
                    {
                        first = Math.Max(0, job.Steps.Count - shown);
                    }
                    lines.Add(new(new Fragment($"  Steps ({progress}/{job.Steps.Count})", Color.Grey, true),
                        new Fragment(hidden ? $"  +{job.Steps.Count - shown} more" : "", Color.Grey),
                        new Fragment("TIME ", Color.Grey, true, true)));
                    stepRoom--;
                    for (int i = first; i < first + shown; i++)
                    {
                        JobStep step = job.Steps[i];
                        bool running = step.Status == StepStatus.Running;
                        string duration = step.Status is StepStatus.Skipped or StepStatus.Canceled ? "-"
                            : step.CompletedAt is null && !running ? "-" : Display.Duration((step.CompletedAt ?? snapshot.CapturedAt) - step.StartedAt);
                        lines.Add(new(new Fragment($" {Display.Step(step.Status, snapshot.CapturedAt)} ", Display.StepColor(step.Status)),
                            new Fragment(step.Name, running ? Color.Cyan1 : Color.White, running),
                            new Fragment($" {duration} ", running ? Color.Cyan1 : Color.Grey, running, true)));
                    }
                    if (job.Steps.Count == 0 && stepRoom > 0)
                    {
                        lines.Add(PaneLine.Text(" Waiting for step telemetry...", Color.Grey));
                    }
                }
            }
            else
            {
                lines.Add(PaneLine.Text(runner.Status == RunnerStatus.Listening ? " Listening for Jobs" : $" {Display.Status(runner.Status)}",
                    Display.StatusColor(runner.Status), true));
                lines.Add(PaneLine.Text($" Repos: {runner.Target}"));
                foreach (string labelLine in LabelLines(runner.Labels, narrow ? width : (int)Math.Round(width * 0.6)))
                    lines.Add(PaneLine.Text(labelLine));
                if (runner.LastJob is { } last)
                {
                    lines.Add(new(new Fragment(" Last: ", Color.Grey), new Fragment(Display.Result(last.Result), Display.ResultColor(last.Result)),
                        new Fragment($" {last.JobName}  {Display.Duration(last.ElapsedAt(snapshot.CapturedAt))}")));
                }
                else
                {
                    lines.Add(PaneLine.Text(" No completed builds yet.", Color.Grey));
                }
            }
            if (runner.CurrentJob is null && runner.Message is not null)
            {
                lines.Add(PaneLine.Text($" {runner.Message}", Color.Yellow));
            }
        }
        if (narrow && lines.Count < available)
        {
            if (snapshot.Runners.Count > 1)
            {
                lines.Add(PaneLine.Text($" Fleet: {snapshot.Runners.Count}  |  [N] next runner", Color.Grey));
            }
        }
        return new PaneContent("Active Job & Step Pipeline", lines, height, joinRight: !narrow);
    }

    private static IEnumerable<string> LabelLines(IReadOnlyList<string> custom, int width)
    {
        string labels = string.Join(", ", RunnerLabels.Effective(custom));
        int budget = Math.Max(1, width - 2 - 9);
        string prefix = " Labels: ";
        while (labels.Length > budget)
        {
            int split = labels.LastIndexOf(", ", budget - 1, StringComparison.Ordinal);
            int take = split > 0 ? split + 1 : budget;
            yield return prefix + labels[..take];
            labels = labels[take..].TrimStart();
            prefix = "         ";
        }
        yield return prefix + labels;
    }
}
