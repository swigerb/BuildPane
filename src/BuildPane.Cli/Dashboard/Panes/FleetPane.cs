using BuildPane.Core.Models;
using Spectre.Console;
using Spectre.Console.Rendering;

namespace BuildPane.Cli.Dashboard.Panes;

internal static class FleetPane
{
    public static IRenderable Render(DashboardSnapshot snapshot, DashboardViewState view, int height)
    {
        var lines = new List<PaneLine>();
        int available = Math.Max(0, height - (height >= 3 ? 2 : 1));
        if (snapshot.Runners.Count > 1)
        {
            if (available >= 15)
            {
                lines.Add(PaneLine.Text(" Fleet", Color.White, true));
                foreach (RunnerState runner in snapshot.Runners.Take(Math.Max(1, height / 4)))
                {
                    lines.Add(new(new Fragment(runner.RunnerId == view.FocusedRunner(snapshot)?.RunnerId ? " > " : "   "),
                        new Fragment(runner.Name), new Fragment($" {Display.Status(runner.Status)} ", Display.StatusColor(runner.Status), Right: true)));
                }
            }
            else
            {
                lines.Add(PaneLine.Text($" Fleet: {string.Join("  ", snapshot.Runners.Select(runner => $"{(runner.RunnerId == view.FocusedRunner(snapshot)?.RunnerId ? ">" : "")}{runner.Name} {Display.StatusIcon(runner.Status)}"))}", Color.Grey));
            }
        }

        lines.Add(PaneLine.Text(" Host resources", Color.White, true));
        HostMetricsSnapshot? host = snapshot.Host;
        if (host is null)
        {
            lines.Add(PaneLine.Text(" CPU  --  RAM  --  Disk  --", Color.Grey));
        }
        else
        {
            lines.Add(Gauge("CPU ", host.CpuPercent, false));
            lines.Add(Gauge("RAM ", Display.MemoryPercent(host), false, memory: host));
            if (host.Disks.Count == 0)
            {
                lines.Add(Gauge("Disk", null, true));
            }
            else
            {
                foreach (DiskMetrics disk in host.Disks.Take(available >= 15 ? 2 : 1))
                {
                    double? percent = disk.TotalBytes > 0 ? 100d * disk.FreeBytes / disk.TotalBytes : null;
                    lines.Add(Gauge("Disk", percent, true, disk.IsLow));
                }
            }
        }

        if (lines.Count < available)
        {
            lines.Add(PaneLine.Text(" Recent runs", Color.White, true));
        }
        foreach (JobExecution job in snapshot.RecentRuns.Take(Math.Min(8, Math.Max(0, available - lines.Count))))
        {
            string duration = Display.Duration(job.ElapsedAt(snapshot.CapturedAt)).PadLeft(6);
            string relative = Display.Relative(job.CompletedAt ?? job.StartedAt, snapshot.CapturedAt).PadLeft(8);
            lines.Add(new(new Fragment($" {Display.Result(job.Result)} ", Display.ResultColor(job.Result)),
                new Fragment($"{job.Repository ?? job.RunnerId}/{job.JobName}"),
                new Fragment($"{duration}{relative} ", Color.Grey, Right: true)));
        }
        if (snapshot.RecentRuns.Count == 0 && lines.Count < available)
        {
            lines.Add(PaneLine.Text(" No recent builds.", Color.Grey));
        }
        return new PaneContent("Fleet / Host / Recent Runs", lines, height, joinLeft: true);
    }

    private static PaneLine Gauge(string label, double? value, bool free, bool low = false, HostMetricsSnapshot? memory = null)
    {
        Color color = !value.HasValue ? Color.Grey : free
            ? (low || value < 10 ? Color.Red : value < 25 ? Color.Yellow : Color.Green)
            : value >= 90 ? Color.Red : value >= 75 ? Color.Yellow : Color.Green;
        int filled = value.HasValue ? (int)Math.Clamp(Math.Round(value.Value / 10), 0, 10) : 0;
        string description = memory?.MemoryUsedBytes is long used && memory.MemoryTotalBytes is long total
            ? $"{Display.Bytes(used)}/{Display.Bytes(total)} ({Display.Percent(value)})"
            : $"{Display.Percent(value)}{(free ? " free" : "")}";
        if (low)
        {
            description += " ! LOW";
        }
        return new(new Fragment($" {label} ", Color.Grey), new Fragment(value.HasValue ? new string('█', filled) + new string('░', 10 - filled) : new string('░', 10), color),
            new Fragment($" {description} ", color, Right: true));
    }
}
