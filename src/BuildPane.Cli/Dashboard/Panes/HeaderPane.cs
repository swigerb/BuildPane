using BuildPane.Core.Models;
using Spectre.Console;
using Spectre.Console.Rendering;

namespace BuildPane.Cli.Dashboard.Panes;

internal static class HeaderPane
{
    public static int Height(DashboardSnapshot snapshot, int width, string? notice = null) =>
        notice is not null || snapshot.Alerts.Count > 0 || snapshot.SupportWarnings().Any() || width < 100 && HasUpdate(snapshot) ? 3 : 2;

    private static bool HasUpdate(DashboardSnapshot snapshot) =>
        snapshot.Runners.Any(runner => RunnerVersion.IsOutdated(runner.RunnerVersion, snapshot.LatestRunnerVersion) == true);

    public static IRenderable Render(DashboardSnapshot snapshot, DashboardMode mode, int width, string? notice = null, string? machine = null, ReleaseVersion? newer = null)
    {
        int height = Height(snapshot, width, notice);
        bool update = HasUpdate(snapshot);
        // Narrow terminals have only the notice, which goes away.
        string updates = (update ? "[runner update]" : "") + (update && newer is not null ? " " : "") + (newer is null ? "" : $"[BuildPane {newer}]");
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
            : listening > 0 ? Color.Lime : offline > 0 ? Color.Red : Color.Grey;
        string modeText = machine is not null ? $"{machine} (view only)" : mode == DashboardMode.Attached ? "Attached to Daemon" : "Local";
        string runtime = Display.Duration(snapshot.Totals.TotalDuration);
        string saved = decimal.Round(snapshot.Totals.LinuxEquivalentMinutesSaved, 0, MidpointRounding.AwayFromZero)
            .ToString("0", System.Globalization.CultureInfo.InvariantCulture) + " min";
        // Dollars alone would hide older runs, which have only minutes.
        string shortest = snapshot.Totals is { DollarsSaved: not null, UnpricedRuns: 0 } ? Display.Dollars(snapshot.Totals.DollarsSaved) : saved;
        if (snapshot.Totals.DollarsSaved is { } dollars) saved += ", " + Display.Dollars(dollars);
        string stats = width < 75 ? shortest : $"Runtime {runtime} | {saved} saved";
        var branding = new List<Fragment> { new(" BuildPane", Color.Cyan1, true) };
        if (width >= 50)
        {
            branding.Add(new Fragment($" v{snapshot.Version}", Color.Grey));
        }
        branding.Add(new Fragment("  ", Color.Grey));
        branding.Add(new Fragment(state, color, true));
        if (snapshot.Alerts.Count > 0) branding.Add(new Fragment($"  ! {snapshot.Alerts.Count} {(snapshot.Alerts.Count == 1 ? "alert" : "alerts")}", Color.Yellow, true));
        branding.Add(new Fragment($"  {modeText}", Color.Grey));
        int brandingWidth = branding.Sum(fragment => new Segment(fragment.Text).CellCount());
        if (width >= 60)
        {
            if (brandingWidth + stats.Length + 1 > width) stats = $"{saved} saved";
            if (brandingWidth + stats.Length + 1 > width) stats = shortest;
            if (brandingWidth + stats.Length + 1 <= width) branding.Add(new Fragment(stats, Color.White, Right: true));
        }
        string summary = $" Runners: {snapshot.Runners.Count}  |  ";
        string counts = Counts(listening, building - draining, draining, recycling, offline, paused, transitional, transition, false, width >= 100);
        if (summary.Length + counts.Length + (width >= 100 && updates.Length > 0 ? updates.Length + 1 : 0) + 1 > width)
            counts = Counts(listening, building - draining, draining, recycling, offline, paused, transitional, transition, true, width >= 100);
        summary += counts;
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
                string prefix = $" | {snapshot.Runners.Count}: ";
                counts = Counts(listening, building - draining, draining, recycling, offline, paused, transitional, transition, false, false);
                if (width < 75 || summary.Length + prefix.Length + counts.Length > width)
                    counts = Counts(listening, building - draining, draining, recycling, offline, paused, transitional, transition, true, false);
                fleetCounts = prefix + counts;
            }
            string work = host.Disks.Count > 0 ? $"  _work: {Display.WorkSize(host.Disks[0].WorkBytes)}" : "";
            if (summary.Length + work.Length + fleetCounts.Length <= width) summary += work;
            summary += fleetCounts;
        }
        var fleet = new List<Fragment> { new(summary, Color.Grey) };
        if (width >= 100 && updates.Length > 0) fleet.Add(new Fragment(updates, Color.Grey, Right: true));
        var lines = new List<PaneLine> { new(branding.ToArray()), new(fleet.ToArray()) };
        if (height == 3)
        {
            var extra = new List<Fragment>();
            notice ??= Alert(snapshot, width - 2) ?? (snapshot.LastCleanup is { } cleanup && snapshot.CapturedAt - cleanup.CompletedAt < TimeSpan.FromHours(1) ? Display.Cleanup(cleanup) : null);
            if (notice is not null) extra.Add(new Fragment($" {notice}", Color.Yellow));
            if (width < 100 && update && (notice is null || new Segment(PaneContent.Clean(notice)).CellCount() + 1 + "[runner update]".Length + 1 <= width))
                extra.Add(new Fragment("[runner update]", Color.Grey, Right: true));
            lines.Add(new(extra.ToArray()));
        }
        return new PaneContent("", lines, height, false);
    }

    /// <summary>One alert or warning at a time, five seconds each.</summary>
    private static string? Alert(DashboardSnapshot snapshot, int width)
    {
        string[] warnings = [.. snapshot.SupportWarnings().Select(warning => warning.Text)];
        int count = snapshot.Alerts.Count + warnings.Length;
        if (count == 0) return null;
        int index = (int)(snapshot.CapturedAt.ToUnixTimeSeconds() / 5 % count);
        string position = count == 1 ? "! " : $"! {index + 1}/{count} ";
        int room = Math.Max(0, width - position.Length);
        return position + (index < snapshot.Alerts.Count ? Display.Alert(snapshot.Alerts[index], room) : PaneContent.Shorten(warnings[index - snapshot.Alerts.Count], room));
    }

    private static string Counts(int listening, int building, int draining, int recycling, int offline, int paused, int transitional, string? transition, bool compact, bool empty)
    {
        var counts = new List<string>();
        void Add(int count, string label, string shortLabel)
        {
            if (count > 0 || empty && shortLabel is "l" or "b" or "r" or "o") counts.Add(compact ? $"{count}{shortLabel}" : $"{count} {label}");
        }
        Add(listening, "listening", "l");
        Add(building, "building", "b");
        Add(draining, "draining", "d");
        Add(recycling, "recycling", "r");
        Add(offline, "offline", "o");
        Add(paused, "paused", "p");
        if (transitional > 0) counts.Add(compact ? $"{transitional}t" : $"{transitional} {transition?.ToLowerInvariant()}");
        return string.Join(empty ? "  " : " ", counts);
    }
}
