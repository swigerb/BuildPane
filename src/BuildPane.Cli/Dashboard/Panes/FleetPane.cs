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
                // A runner with an alert must not be among the hidden ones while there is room for it.
                RunnerState[] runners = snapshot.Runners.OrderBy(runner => HasAlert(snapshot, runner) ? 0 : 1).ToArray();
                int selected = -1;
                for (int index = 0; index < snapshot.Runners.Count; index++)
                    if (runners[index].RunnerId == view.FocusedRunnerId) { selected = index; break; }
                int first = selected >= shown ? selected - shown + 1 : 0;
                foreach (RunnerState runner in runners.Skip(first).Take(shown))
                {
                    bool focused = runner.RunnerId == view.FocusedRunnerId || snapshot.Runners.Count == 1;
                    string id = PaneContent.Shorten(runner.RunnerId, 18);
                    string marker = focused ? " > " : "   ";
                    JobAlert? alert = snapshot.Alerts.FirstOrDefault(item => item.RunnerId == runner.RunnerId);
                    string icon = alert is null ? $" {Display.StatusIcon(runner.Status)} " : $" ! {Display.Alert(alert.Kind)} ";
                    int budget = Math.Max(0, contentWidth - PaneContent.Cells(marker + id + icon));
                    string detail = runner.CurrentJob is { } job ? Detail(job.Repository ?? runner.Target, job.JobName, budget) : PaneContent.Shorten("idle", budget);
                    lines.Add(new(new Fragment(marker, Color.Cyan1),
                        new Fragment(id), new Fragment(icon, alert is null ? Display.StatusColor(runner.Status) : Color.Yellow, alert is not null),
                        new Fragment(detail, Color.Grey, Right: true)));
                }
                if (snapshot.Runners.Count > shown)
                {
                    int hidden = runners.Where((runner, index) => (index < first || index >= first + shown) && HasAlert(snapshot, runner)).Count();
                    lines.Add(new(new Fragment($"  +{snapshot.Runners.Count - shown} more", Color.Grey), new Fragment(hidden == 0 ? "" : $"  ! {hidden} with an alert", Color.Yellow, true)));
                }
                JobAlert[] unmatched = snapshot.Alerts.Where(alert => alert.RunnerId is null).ToArray();
                if (unmatched.Length > 0 && lines.Count + 4 < available)
                    lines.Add(PaneLine.Text(PaneContent.Shorten($"   ! {Display.Alert(unmatched[0].Kind)}: {(unmatched.Length == 1 ? unmatched[0].Job : $"{unmatched.Length} jobs")}", contentWidth), Color.Yellow, true));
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
            DiskMetrics[] disks = host.Disks.Take(available >= 15 ? 2 : 1).ToArray();
            int size = GaugeSize(host, disks, width, contentWidth);
            lines.Add(Gauge("CPU ", host.CpuPercent, size, width, contentWidth));
            lines.Add(Gauge("RAM ", Display.MemoryPercent(host), size, width, contentWidth, memory: host));
            if (disks.Length == 0)
            {
                lines.Add(Gauge("Disk", null, size, width, contentWidth));
            }
            else
            {
                foreach (DiskMetrics disk in disks)
                {
                    lines.Add(Gauge("Disk", Display.DiskPercent(disk), size, width, contentWidth, disk: disk));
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

    private static bool HasAlert(DashboardSnapshot snapshot, RunnerState runner) => snapshot.Alerts.Any(alert => alert.RunnerId == runner.RunnerId);

    private static string Detail(string repository, string job, int width)
    {
        string full = $"{repository}/{job}";
        if (PaneContent.Cells(full) <= width) return full;
        if (width >= 3 && PaneContent.Cells(job) + 2 <= width) return "…/" + job;
        return PaneContent.Shorten(job, width);
    }

    private static int GaugeSize(HostMetricsSnapshot host, DiskMetrics[] disks, int width, int contentWidth)
    {
        int longest = Math.Max(PaneContent.Cells(" CPU  " + GaugeDescription("CPU ", host.CpuPercent, width)),
            PaneContent.Cells(" RAM  " + GaugeDescription("RAM ", Display.MemoryPercent(host), width, memory: host)));
        if (disks.Length == 0) longest = Math.Max(longest, PaneContent.Cells(" Disk " + GaugeDescription("Disk", null, width)));
        foreach (DiskMetrics disk in disks)
            longest = Math.Max(longest, PaneContent.Cells(" Disk " + GaugeDescription("Disk", Display.DiskPercent(disk), width, disk: disk)));
        return longest + 10 <= contentWidth ? 10 : 4;
    }

    private static string GaugeDescription(string label, double? value, int width, HostMetricsSnapshot? memory = null, DiskMetrics? disk = null)
    {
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
        return label == "Disk" ? $" {description}" : $" {description} ";
    }

    private static PaneLine Gauge(string label, double? value, int size, int width, int contentWidth, HostMetricsSnapshot? memory = null, DiskMetrics? disk = null)
    {
        Color color = Display.ResourceColor(value);
        int filled = value.HasValue ? (int)Math.Clamp(Math.Round(value.Value * size / 100), 0, size) : 0;
        string description = GaugeDescription(label, value, width, memory, disk);
        string prefix = $" {label} ";
        if (PaneContent.Cells(prefix + description) + size > contentWidth)
        {
            if (disk is not null) description = description.TrimStart().Replace(" · ", " ", StringComparison.Ordinal);
            else description = description.Trim();
        }
        return new(new Fragment(prefix, Color.Grey), new Fragment(value.HasValue ? new string('█', filled) + new string('░', size - filled) : new string('░', size), color),
            new Fragment(description, color, Right: true));
    }
}
