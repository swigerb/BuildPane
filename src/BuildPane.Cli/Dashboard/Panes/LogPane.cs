using BuildPane.Core.Models;
using Spectre.Console;
using Spectre.Console.Rendering;

namespace BuildPane.Cli.Dashboard.Panes;

internal static class LogPane
{
    public static IRenderable Render(DashboardViewState view, int height)
    {
        var lines = new List<PaneLine>
        {
            new(new Fragment(view.WarningsOnly ? " WARN/ERR " : " ALL ", Color.Cyan1),
                new Fragment(view.Paused ? "[PAUSED]" : "LIVE", view.Paused ? Color.Yellow : Color.Green)),
        };
        IReadOnlyList<LogEntry> entries = view.Logs.Visible();
        int remaining = Math.Max(0, height - 4);
        foreach (LogEntry entry in entries.TakeLast(remaining))
        {
            Color color = entry.Severity switch
            {
                LogSeverity.Error => Color.Red,
                LogSeverity.Warning => Color.Yellow,
                LogSeverity.Notice => Color.Cyan1,
                _ => Color.Grey,
            };
            lines.Add(new(new Fragment($" {entry.Timestamp:HH:mm:ss} ", Color.Grey), new Fragment(entry.Text, color)));
        }
        return new PaneContent("Live Output & Diagnostics", lines, height);
    }
}
