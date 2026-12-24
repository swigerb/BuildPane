using BuildPane.Core.Models;
using Spectre.Console;
using Spectre.Console.Rendering;

namespace BuildPane.Cli.Dashboard.Panes;

internal static class FleetPane
{
    public static IRenderable Render(DashboardSnapshot snapshot, DashboardViewState view, int height, int width = 64)
    {
        var lines = new List<PaneLine>();
        int available = Math.Max(0, height - (height >= 3 ? 2 : 1));
        int contentWidth = Math.Max(0, width - (height >= 3 && width >= 3 ? 2 : 0));
        if (snapshot.Runners.Count > 0)
        {
            if (available >= 1)
            {
                lines.Add(PaneLine.Text(" Fleet", Color.White, true));
                int limit = Math.Clamp(available - 7, 1, 6);
                int shown = snapshot.Runners.Count > limit ? Math.Max(1, limit - 1) : snapshot.Runners.Count;
                int selected = -1;
                for (int index = 0; index < snapshot.Runners.Count; index++)
                    if (snapshot.Runners[index].RunnerId == view.FocusedRunnerId) { selected = index; break; }
                int first = selected >= shown ? selected - shown + 1 : 0;
                foreach (RunnerState runner in snapshot.Runners.Skip(first).Take(shown))
                {
                    bool focused = runner.RunnerId == view.FocusedRunnerId || snapshot.Runners.Count == 1;
                    string id = PaneContent.Shorten(runner.RunnerId, 18);
                    string marker = focused ? " > " : "   ";
                    string icon = $" {Display.StatusIcon(runner.Status)} ";
                    int budget = Math.Max(0, contentWidth - PaneContent.Cells(marker + id + icon));
                    string detail = runner.CurrentJob is { } job ? Detail(job.Repository ?? runner.Target, job.JobName, budget) : PaneContent.Shorten("idle", budget);
                    lines.Add(new(new Fragment(marker, Color.Cyan1),
                        new Fragment(id), new Fragment(icon, Display.StatusColor(runner.Status)),
                        new Fragment(detail, Color.Grey, Right: true)));
                }
                if (snapshot.Runners.Count > shown) lines.Add(PaneLine.Text($"  +{snapshot.Runners.Count - shown} more", Color.Grey));
            }
        }

        if (lines.Count < available) lines.Add(PaneLine.Text(" Host resources", Color.White, true));
        HostMetricsSnapshot? host = snapshot.Host;
        if (host is null)
        {
            lines.Add(PaneLine.Text(" CPU  --  RAM  --  Disk  --", Color.Grey));
        }
        else
        {
            lines.Add(Gauge("CPU ", host.CpuPercent, width));
            lines.Add(Gauge("RAM ", Display.MemoryPercent(host), width, memory: host));
            if (host.Disks.Count == 0)
            {
                lines.Add(Gauge("Disk", null, width));
            }
            else
            {
                foreach (DiskMetrics disk in host.Disks.Take(available >= 15 ? 2 : 1))
                {
                    lines.Add(Gauge("Disk", Display.DiskPercent(disk), width, disk: disk));
                    if (width < 52 && lines.Count < available)
                        lines.Add(PaneLine.Text($" _work: {Display.WorkSize(disk.WorkBytes)}", Color.Grey));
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

    private static string Detail(string repository, string job, int width)
    {
        string full = $"{repository}/{job}";
        if (PaneContent.Cells(full) <= width) return full;
        if (width >= 3 && PaneContent.Cells(job) + 2 <= width) return "…/" + job;
        return PaneContent.Shorten(job, width);
    }

    private static PaneLine Gauge(string label, double? value, int width, HostMetricsSnapshot? memory = null, DiskMetrics? disk = null)
    {
        Color color = Display.ResourceColor(value);
        int size = width < 52 ? 4 : 10;
        int filled = value.HasValue ? (int)Math.Clamp(Math.Round(value.Value * size / 100), 0, size) : 0;
        string description = Display.ResourcePercent(value);
        if (memory?.MemoryUsedBytes is long used && memory.MemoryTotalBytes is long total && width >= 52)
            description = $"{Display.Bytes(used)}/{Display.Bytes(total)} ({description})";
        if (disk is not null)
        {
            string free = disk.TotalBytes > 0 ? Display.Capacity(disk.FreeBytes) : "--";
            description = value.HasValue ? $"{description} used" : "--";
            description += $" · {free} free";
            if (disk.IsLow)
            {
                if (width < 45 && value.HasValue) description = $"{Display.ResourcePercent(value)} · {free} free";
                description += " ! LOW";
            }
            if (width >= 52) description += $" (_work: {Display.WorkSize(disk.WorkBytes)})";
        }
        if (label == "Disk" && disk is null) description = "--";
        return new(new Fragment($" {label} ", Color.Grey), new Fragment(value.HasValue ? new string('█', filled) + new string('░', size - filled) : new string('░', size), color),
            new Fragment(label == "Disk" ? $" {description}" : $" {description} ", color, Right: true));
    }
}
