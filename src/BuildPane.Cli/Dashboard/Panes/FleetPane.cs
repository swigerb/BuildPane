using BuildPane.Core.Models;
using Spectre.Console;
using Spectre.Console.Rendering;

namespace BuildPane.Cli.Dashboard.Panes;

internal static class FleetPane
{
    public static IRenderable Render(DashboardSnapshot snapshot, DashboardViewState view, int height)
    {
        var lines = new List<PaneLine>();
        if (snapshot.Runners.Count > 1)
        {
            lines.Add(PaneLine.Text(" Fleet", Color.White, true));
            foreach (RunnerState runner in snapshot.Runners.Take(Math.Max(1, height / 4)))
            {
                lines.Add(new(new Fragment(runner.RunnerId == view.FocusedRunner(snapshot)?.RunnerId ? " > " : "   "),
                    new Fragment(runner.Name), new Fragment($"  {Display.Status(runner.Status)}", Display.StatusColor(runner.Status))));
            }
        }

        lines.Add(PaneLine.Text(" Host resources (_work free)", Color.White, true));
        HostMetricsSnapshot? host = snapshot.Host;
        if (host is null)
        {
            lines.Add(PaneLine.Text(" CPU  --  RAM  --  Disk  --", Color.Grey));
        }
        else
        {
            lines.Add(Gauge("CPU ", host.CpuPercent, false));
            lines.Add(Gauge("RAM ", Display.MemoryPercent(host), false));
            if (host.Disks.Count == 0)
            {
                lines.Add(Gauge("Disk", null, true));
            }
            else
            {
                foreach (DiskMetrics disk in host.Disks.Take(2))
                {
                    double? percent = disk.TotalBytes > 0 ? 100d * disk.FreeBytes / disk.TotalBytes : null;
                    lines.Add(Gauge("Disk", percent, true, disk.IsLow));
                }
            }
        }

        lines.Add(PaneLine.Text(" Recent runs", Color.White, true));
        foreach (JobExecution job in snapshot.RecentRuns.Take(8))
        {
            lines.Add(new(new Fragment($" {Display.Result(job.Result)} ", Display.ResultColor(job.Result)),
                new Fragment($"{job.Repository ?? job.RunnerId}/{job.JobName}  "),
                new Fragment($"{Display.Duration(job.ElapsedAt(snapshot.CapturedAt))}  {Display.Relative(job.CompletedAt ?? job.StartedAt, snapshot.CapturedAt)}", Color.Grey)));
        }
        if (snapshot.RecentRuns.Count == 0)
        {
            lines.Add(PaneLine.Text(" No recent builds.", Color.Grey));
        }
        return new PaneContent("Fleet / Host / Recent Runs", lines, height, joinLeft: true);
    }

    private static PaneLine Gauge(string label, double? value, bool free, bool low = false)
    {
        Color color = !value.HasValue ? Color.Grey : free
            ? (low || value < 10 ? Color.Red : value < 25 ? Color.Yellow : Color.Green)
            : value >= 90 ? Color.Red : value >= 75 ? Color.Yellow : Color.Green;
        int filled = value.HasValue ? (int)Math.Clamp(Math.Round(value.Value / 10), 0, 10) : 0;
        return new(new Fragment($" {label} ", Color.Grey), new Fragment(value.HasValue ? new string('#', filled) + new string('.', 10 - filled) : "----------", color),
            new Fragment($" {Display.Percent(value)}", color));
    }
}
