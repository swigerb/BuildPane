using BuildPane.Core.Models;
using Spectre.Console;
using Spectre.Console.Rendering;

namespace BuildPane.Cli.Dashboard.Panes;

internal static class LogPane
{
    public static IRenderable Render(DashboardViewState view, int height, RunnerState? runner = null, int width = 80)
    {
        var lines = new List<PaneLine>();
        int remaining = Math.Max(0, height - 2);
        view.Logs.SetRunner(view.FocusedRunnerId is not null ? runner?.RunnerId : null);
        foreach (LogEntry entry in view.Logs.Window(remaining))
        {
            Color color = entry.Severity switch
            {
                LogSeverity.Error => Color.Red,
                LogSeverity.Warning => Color.Yellow,
                LogSeverity.Notice => Color.Cyan1,
                _ => Color.White,
            };
            string marker = (entry.Severity switch
            {
                LogSeverity.Error => "[ERR]",
                LogSeverity.Warning => "[WARN]",
                _ when entry.Source == LogSource.Step => "[step]",
                LogSeverity.Notice => "[note]",
                _ => "",
            }).PadRight(6) + " ";
            lines.Add(new(new Fragment($" {entry.Timestamp:HH:mm:ss} ", Color.Grey),
                new Fragment(marker, Color.Grey), new Fragment(entry.Text, color)));
        }
        if (lines.Count == 0 && view.Machines.Find(runner?.RunnerId) is var (machine, _))
            lines.Add(PaneLine.Text($" For live output run: buildpane watch --machine {machine.Profile.Name}", Color.Grey));
        int scopeBudget = width < 75 ? 12 : width < 100 ? 14 : 35;
        string name = runner?.Name ?? "";
        if (name.Length > scopeBudget) name = name[..(scopeBudget - 1)] + "…";
        string scope = runner is null ? "[ALL RUNNERS]" : $"[{name}]";
        string position = view.Paused ? $" [PAUSED {view.Logs.Offset}/{view.Logs.Count}]" : " [LIVE]";
        return new PaneContent("Live Output & Diagnostics", lines, height, titleLine: new PaneLine(
            new Fragment(width < 75 ? "Live Output" : "Live Output & Diagnostics", Color.Cyan1, true),
            new Fragment($" {scope}", Color.Cyan1),
            new Fragment(view.WarningsOnly ? " [WARN/ERR]" : " [ALL]", Color.Grey),
            new Fragment(position, view.Paused ? Color.Yellow : Color.Lime)));
    }
}
