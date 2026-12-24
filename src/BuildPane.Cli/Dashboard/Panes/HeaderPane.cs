using BuildPane.Core.Models;
using Spectre.Console;
using Spectre.Console.Rendering;

namespace BuildPane.Cli.Dashboard.Panes;

internal static class HeaderPane
{
    public static int Height(DashboardSnapshot snapshot, int width, string? notice = null) =>
        notice is not null || width < 100 && HasUpdate(snapshot) ? 3 : 2;

    private static bool HasUpdate(DashboardSnapshot snapshot) =>
        snapshot.Runners.Any(runner => RunnerVersion.IsOutdated(runner.RunnerVersion, snapshot.LatestRunnerVersion) == true);

    public static IRenderable Render(DashboardSnapshot snapshot, DashboardMode mode, int width, string? notice = null)
    {
        int height = Height(snapshot, width, notice);
        bool update = HasUpdate(snapshot);
        int listening = snapshot.Runners.Count(runner => runner.Status == RunnerStatus.Listening);
        int building = snapshot.Runners.Count(runner => runner.Status is RunnerStatus.Busy or RunnerStatus.Draining);
        int recycling = snapshot.Runners.Count(runner => runner.Status == RunnerStatus.Recycling);
        int offline = snapshot.Runners.Count(runner => runner.Status is RunnerStatus.Stopped or RunnerStatus.BackingOff
            or RunnerStatus.NeedsRegistration or RunnerStatus.Faulted);
        int paused = snapshot.Runners.Count(runner => runner.Status == RunnerStatus.Paused);
        int draining = snapshot.Runners.Count(runner => runner.Status == RunnerStatus.Draining);
        int transitional = snapshot.Runners.Count(runner => runner.Status is RunnerStatus.Starting or RunnerStatus.Stopping
            or RunnerStatus.Updating or RunnerStatus.Reconnecting);
        string? transition = snapshot.Runners.FirstOrDefault(runner => runner.Status is RunnerStatus.Starting or RunnerStatus.Stopping
            or RunnerStatus.Updating or RunnerStatus.Reconnecting)?.Status.ToString();
        string state = draining > 0 && building == draining ? "· Draining" : building > 0 ? "⚙ Building" : recycling > 0 ? "↻ Recycling"
            : listening > 0 ? "● Listening" : offline > 0 ? "✖ Offline" : transition is not null ? $"· {transition}" : paused > 0 ? "‖ Paused" : snapshot.Runners.Count == 0 ? "No runners" : "Runners active";
        Color color = building > 0 ? Color.Yellow : recycling > 0 ? Color.Cyan1
            : listening > 0 ? Color.Green : offline > 0 ? Color.Red : Color.Grey;
        string modeText = mode == DashboardMode.Attached ? "Attached to Daemon" : "Local";
        string uptime = Display.Duration(snapshot.CapturedAt - snapshot.StartedAt);
        string saved = decimal.Round(snapshot.Totals.LinuxEquivalentMinutesSaved, 0, MidpointRounding.AwayFromZero)
            .ToString("0", System.Globalization.CultureInfo.InvariantCulture);
        string stats = width < 75 ? $"{saved} min"
            : width < 100 ? $"{uptime}  |  {saved} min" : $"Uptime {uptime}  |  {saved} min saved";
        var branding = new List<Fragment> { new(" BuildPane", Color.Cyan1, true) };
        if (width >= 50)
        {
            branding.Add(new Fragment($" v{snapshot.Version}", Color.Grey));
        }
        branding.Add(new Fragment("  ", Color.Grey));
        branding.Add(new Fragment(state, color, true));
        branding.Add(new Fragment($"  {modeText}", Color.Grey));
        if (width >= 60) branding.Add(new Fragment(stats, Color.White, Right: true));
        string summary = $" Runners: {snapshot.Runners.Count}  |  {listening} listening  {building} building  {recycling} recycling  {offline} offline";
        if (paused > 0) summary += $"  {paused} paused";
        if (draining > 0) summary += $"  {draining} draining";
        if (transitional > 0) summary += $"  {transitional} {transition?.ToLowerInvariant()}";
        if (width < 100 && snapshot.Host is { } host)
        {
            summary = $" CPU {Display.ResourcePercent(host.CpuPercent)} RAM {Display.ResourcePercent(Display.MemoryPercent(host))} Disk {Display.Disk(host)} used";
            if (host.Disks.Any(disk => disk.IsLow))
            {
                summary += " !";
            }
            string fleetCounts = "";
            if (snapshot.Runners.Count > 1)
            {
                var counts = new List<string>();
                if (listening > 0) counts.Add(width < 75 ? $"{listening}l" : $"{listening} listening");
                if (building > 0) counts.Add(width < 75 ? $"{building}b" : $"{building} building");
                if (draining > 0) counts.Add(width < 75 ? $"{draining}d" : $"{draining} draining");
                if (recycling > 0) counts.Add(width < 75 ? $"{recycling}r" : $"{recycling} recycling");
                if (offline > 0) counts.Add(width < 75 ? $"{offline}o" : $"{offline} offline");
                if (paused > 0) counts.Add(width < 75 ? $"{paused}p" : $"{paused} paused");
                if (transitional > 0) counts.Add(width < 75 ? $"{transitional}t" : $"{transitional} {transition?.ToLowerInvariant()}");
                fleetCounts = $" | {snapshot.Runners.Count}: {string.Join(" ", counts)}";
            }
            string work = host.Disks.Count > 0 ? $"  _work: {Display.WorkSize(host.Disks[0].WorkBytes)}" : "";
            if (summary.Length + work.Length + fleetCounts.Length <= width) summary += work;
            summary += fleetCounts;
        }
        var fleet = new List<Fragment> { new(summary, Color.Grey) };
        if (width >= 100 && update) fleet.Add(new Fragment("[runner update]", Color.Grey, Right: true));
        var lines = new List<PaneLine> { new(branding.ToArray()), new(fleet.ToArray()) };
        if (height == 3)
        {
            var extra = new List<Fragment>();
            if (notice is not null) extra.Add(new Fragment($" {notice}", Color.Yellow));
            if (width < 100 && update && (notice is null || new Segment(PaneContent.Clean(notice)).CellCount() + 1 + "[runner update]".Length + 1 <= width))
                extra.Add(new Fragment("[runner update]", Color.Grey, Right: true));
            lines.Add(new(extra.ToArray()));
        }
        return new PaneContent("", lines, height, false);
    }
}
