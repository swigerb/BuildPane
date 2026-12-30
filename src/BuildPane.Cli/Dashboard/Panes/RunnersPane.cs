using BuildPane.Cli.Machines;
using BuildPane.Core.Models;
using Spectre.Console;
using Spectre.Console.Rendering;

namespace BuildPane.Cli.Dashboard.Panes;

internal static class RunnersPane
{
    public static IRenderable Render(DashboardSnapshot snapshot, DashboardViewState view, int height, int width)
    {
        string title = $"Runners ({snapshot.Runners.Count})";
        if (snapshot.Runners.Count == 0)
            return new PaneContent(title, [PaneLine.Text(" No runners configured."), PaneLine.Text(" Add a runner with buildpane init.")], height);

        int available = Math.Max(1, height - (height >= 3 ? 2 : 1));
        int contentWidth = Math.Max(0, width - (height >= 3 && width >= 3 ? 2 : 0));
        int selected = view.RunnerIndexFor(snapshot);
        List<PaneLine> details = available >= 8 ? Details(snapshot, view, snapshot.Runners[selected], contentWidth) : [];
        bool hint = available >= 5;
        int rows = Math.Max(1, available - details.Count - (hint ? 1 : 0));
        int start = Math.Max(0, Math.Min(selected - rows / 2, snapshot.Runners.Count - rows));
        int end = Math.Min(snapshot.Runners.Count, start + rows);
        int idWidth = Math.Clamp(snapshot.Runners.Max(runner => PaneContent.Cells(runner.RunnerId)), 4, Math.Max(4, contentWidth / 3));

        var lines = new List<PaneLine>();
        for (int index = start; index < end; index++)
            lines.Add(Row(snapshot, snapshot.Runners[index], index == selected, idWidth, contentWidth));
        while (lines.Count < rows) lines.Add(PaneLine.Text(""));
        lines.AddRange(details);
        if (hint)
        {
            string position = snapshot.Runners.Count > rows ? $"{start + 1}-{end} of {snapshot.Runners.Count} " : "";
            lines.Add(new(new Fragment(" ↑/↓ select  Enter show on Overview  T processes", Color.Grey), new Fragment(position, Color.Grey, Right: true)));
        }
        return new PaneContent(title, lines, height);
    }

    private static PaneLine Row(DashboardSnapshot snapshot, RunnerState runner, bool selected, int idWidth, int width)
    {
        JobAlert? alert = snapshot.Alerts.FirstOrDefault(item => item.RunnerId == runner.RunnerId);
        Color color = alert is null ? Display.StatusColor(runner.Status) : Color.Yellow;
        string marker = selected ? ">" : " ";
        string id = Pad(PaneContent.Shorten(runner.RunnerId, idWidth), idWidth);
        string status = $" {(alert is null ? Display.StatusIcon(runner.Status) : "!")} " + Pad(alert is null ? StatusText(runner.Status) : Display.Alert(alert.Kind), 14);
        string usage = runner.MemoryBytes is { } memory && width >= 60 ? $" {Display.Percent(runner.CpuPercent),4} {Display.Bytes(memory)} " : "";
        string elapsed = usage + (runner.CurrentJob is { } active ? $" {Display.Duration(active.ElapsedAt(snapshot.CapturedAt))} " : "");
        int budget = Math.Max(0, width - PaneContent.Cells(marker + id + status + elapsed) - 1);
        string detail = runner.CurrentJob is { } job ? $"{job.Repository ?? runner.Target}/{job.JobName}" : runner.Target;
        return new(new Fragment(marker, Color.Cyan1, true), new Fragment(id, Color.White, selected), new Fragment(status, color),
            new Fragment(" " + PaneContent.Shorten(detail, budget), runner.CurrentJob is null ? Color.Grey : Color.White),
            new Fragment(elapsed, Color.Grey, Right: true));
    }

    private static List<PaneLine> Details(DashboardSnapshot snapshot, DashboardViewState view, RunnerState runner, int width)
    {
        string version = runner.RunnerVersion is null ? "" : $"  |  v{runner.RunnerVersion}";
        string kind = runner.Ephemeral ? "  |  ephemeral" : "";
        var lines = new List<PaneLine>
        {
            PaneLine.Text(PaneContent.Shorten($" {runner.Name}  |  {runner.Target}{version}{kind}", width), Color.White, true),
            PaneLine.Text(PaneContent.Shorten($" Labels: {string.Join(", ", RunnerLabels.Effective(runner.Labels))}", width), Color.Grey),
        };
        if (runner.Message is not null) lines.Add(PaneLine.Text(PaneContent.Shorten($" {runner.Message}", width), Color.Yellow));
        foreach (JobAlert alert in snapshot.Alerts.Where(alert => alert.RunnerId == runner.RunnerId).Take(2))
            lines.Add(PaneLine.Text(" ! " + Display.AlertText(alert.Reason, alert, Math.Max(0, width - 3)), Color.Yellow));
        (MachineState Machine, string Id)? other = view.Machines.Find(runner.RunnerId);
        DashboardSnapshot source = other is var (machine, _) ? machine.Snapshot! with { CapturedAt = snapshot.CapturedAt } : snapshot;
        foreach ((_, string warning) in source.SupportWarnings().Where(warning => warning.RunnerId == (other?.Id ?? runner.RunnerId)))
            lines.Add(PaneLine.Text(PaneContent.Shorten(" ! " + (other is null ? "" : $"On {other.Value.Machine.Profile.Name}: ") + warning, width), Color.Yellow));
        if (other is not null) lines.Add(PaneLine.Text(PaneContent.Shorten($" {(other.Value.Machine.Profile.ViewOnly ? "View only. " : "")}Live output: buildpane watch --machine {other.Value.Machine.Profile.Name}", width), Color.Grey));
        return lines;
    }

    // The header groups these as offline; here the exact state tells the user what to do.
    private static string StatusText(RunnerStatus status) => status switch
    {
        RunnerStatus.Stopped => "Stopped",
        RunnerStatus.BackingOff => "Retrying",
        RunnerStatus.NeedsRegistration => "Unregistered",
        RunnerStatus.Faulted => "Faulted",
        _ => Display.Status(status),
    };

    private static string Pad(string text, int width) => text + new string(' ', Math.Max(0, width - PaneContent.Cells(text)));
}
