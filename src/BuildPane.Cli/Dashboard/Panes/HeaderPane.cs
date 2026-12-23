using BuildPane.Core.Models;
using Spectre.Console;
using Spectre.Console.Rendering;

namespace BuildPane.Cli.Dashboard.Panes;

internal static class HeaderPane
{
    public static IRenderable Render(DashboardSnapshot snapshot, DashboardMode mode, int width)
    {
        int listening = snapshot.Runners.Count(runner => runner.Status == RunnerStatus.Listening);
        int building = snapshot.Runners.Count(runner => runner.Status is RunnerStatus.Busy or RunnerStatus.Draining);
        int recycling = snapshot.Runners.Count(runner => runner.Status == RunnerStatus.Recycling);
        int offline = snapshot.Runners.Count(runner => runner.Status is RunnerStatus.Stopped or RunnerStatus.BackingOff
            or RunnerStatus.NeedsRegistration or RunnerStatus.Faulted);
        string state = building > 0 ? $"⚙ Building {building}" : recycling > 0 ? $"↻ Recycling {recycling}"
            : listening > 0 ? $"● Listening {listening}" : offline > 0 ? $"✖ Offline {offline}" : "No runners";
        Color color = building > 0 ? Color.Yellow : recycling > 0 ? Color.Cyan1
            : listening > 0 ? Color.Green : offline > 0 ? Color.Red : Color.Grey;
        string modeText = mode == DashboardMode.Attached ? "Attached to Daemon" : "Local";
        return new PaneContent("", [
            new(new Fragment(" BuildPane ", Color.Cyan1, true), new Fragment($"v{snapshot.Version}  ", Color.Grey),
                new Fragment(modeText, Color.White), new Fragment("  |  ", Color.Grey),
                new Fragment(state, color)),
            PaneLine.Text($" Uptime {Display.Duration(snapshot.CapturedAt - snapshot.StartedAt)}  |  Minutes Saved: {Display.Number(snapshot.Totals.LinuxEquivalentMinutesSaved)}"),
            PaneLine.Text($" Runners: {snapshot.Runners.Count}  |  PID: {snapshot.ProcessId}", Color.Grey),
        ], 3, false);
    }
}
