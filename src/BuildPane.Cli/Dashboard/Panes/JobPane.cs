using BuildPane.Core.Models;
using Spectre.Console;
using Spectre.Console.Rendering;

namespace BuildPane.Cli.Dashboard.Panes;

internal static class JobPane
{
    public static IRenderable Render(DashboardSnapshot snapshot, DashboardViewState view, int height, bool narrow)
    {
        RunnerState? runner = view.FocusedRunner(snapshot);
        var lines = new List<PaneLine>();
        if (runner is null)
        {
            lines.Add(PaneLine.Text(" Listening for Jobs", Color.Green, true));
            lines.Add(PaneLine.Text(" No runners configured."));
            lines.Add(PaneLine.Text(" Add a runner with buildpane init."));
        }
        else
        {
            if (!narrow || snapshot.Runners.Count > 1)
            {
                lines.Add(new(new Fragment(" Runner ", Color.Grey), new Fragment(runner.Name, Color.White, true),
                    new Fragment($"  {Display.Status(runner.Status)}", Display.StatusColor(runner.Status))));
            }
            if (runner.CurrentJob is { } job)
            {
                lines.Add(PaneLine.Text($" {job.Repository ?? runner.Target}  /  {job.Workflow ?? "-"}"));
                lines.Add(PaneLine.Text($" Job: {job.JobName}  |  {Display.Duration(job.ElapsedAt(snapshot.CapturedAt))}", Color.White, true));
                if (narrow)
                {
                    lines.Add(PaneLine.Text($" Branch: {job.Branch ?? "-"}  |  SHA: {Display.Sha(job.CommitSha)}"));
                    lines.Add(PaneLine.Text($" Actor: {job.Actor ?? "-"}"));
                }
                else
                {
                    lines.Add(PaneLine.Text($" Branch: {job.Branch ?? "-"}  |  SHA: {Display.Sha(job.CommitSha)}  |  Actor: {job.Actor ?? "-"}"));
                    lines.Add(PaneLine.Text(" Steps", Color.Grey, true));
                }
                foreach (JobStep step in job.Steps)
                {
                    TimeSpan duration = (step.CompletedAt ?? snapshot.CapturedAt) - step.StartedAt;
                    lines.Add(new(new Fragment($" {Display.Step(step.Status, snapshot.CapturedAt)} ", Display.StepColor(step.Status)),
                        new Fragment(step.Name), new Fragment($"  {Display.Duration(duration)}", Color.Grey)));
                }
                if (job.Steps.Count == 0)
                {
                    lines.Add(PaneLine.Text(" Waiting for step telemetry...", Color.Grey));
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
            if (runner.Message is not null)
            {
                lines.Add(PaneLine.Text($" {runner.Message}", Color.Yellow));
            }
        }
        if (narrow)
        {
            if (snapshot.Runners.Count > 1)
            {
                lines.Add(PaneLine.Text($" Fleet: {snapshot.Runners.Count}  |  [N] next runner", Color.Grey));
            }
            if (snapshot.Host is { } host)
            {
                lines.Add(PaneLine.Text($" CPU {Display.Percent(host.CpuPercent)}  RAM {Display.Memory(host)}  Disk {Display.Disk(host)}", Color.Grey));
            }
        }
        if (view.Notice is not null)
        {
            lines.Add(PaneLine.Text($" {view.Notice}", Color.Yellow));
        }
        return new PaneContent("Active Job & Step Pipeline", lines, height);
    }
}
