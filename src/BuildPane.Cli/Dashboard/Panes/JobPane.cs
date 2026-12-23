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
            lines.Add(PaneLine.Text(" Listening for Jobs", Color.Green, true));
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
                lines.Add(PaneLine.Text($" {job.Repository ?? runner.Target}  /  {job.Workflow ?? "-"}{(narrow && snapshot.Runners.Count > 1 ? $"  [{runner.Name}]" : "")}"));
                lines.Add(PaneLine.Text($" Job: {job.JobName}  |  {Display.Duration(job.ElapsedAt(snapshot.CapturedAt))}", Color.White, true));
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
                    lines.Add(new(new Fragment("  STEP", Color.Grey, true), new Fragment("TIME ", Color.Grey, true, true)));
                    stepRoom--;
                }
                if (job.Steps.Count == 0 && stepRoom > 0)
                {
                    lines.Add(PaneLine.Text(" Waiting for step telemetry...", Color.Grey));
                }
                else if (stepRoom > 0)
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
                    bool hidden = job.Steps.Count > stepRoom;
                    int shown = hidden ? Math.Max(1, stepRoom - 1) : job.Steps.Count;
                    int first = hidden ? Math.Max(0, active - shown + 1) : 0;
                    if (first + shown > job.Steps.Count)
                    {
                        first = Math.Max(0, job.Steps.Count - shown);
                    }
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
                    if (hidden)
                    {
                        lines.Add(PaneLine.Text($"  +{job.Steps.Count - shown} more", Color.Grey));
                    }
                }
            }
            else
            {
                lines.Add(PaneLine.Text(runner.Status == RunnerStatus.Listening ? " Listening for Jobs" : $" {Display.Status(runner.Status)}",
                    Display.StatusColor(runner.Status), true));
                lines.Add(PaneLine.Text($" Repos: {runner.Target}"));
                lines.Add(PaneLine.Text($" Labels: {(runner.Labels.Count == 0 ? "-" : string.Join(", ", runner.Labels))}"));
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
        if (view.Notice is not null && lines.Count < available)
        {
            lines.Add(PaneLine.Text($" {view.Notice}", Color.Yellow));
        }
        return new PaneContent("Active Job & Step Pipeline", lines, height, joinRight: !narrow);
    }
}
