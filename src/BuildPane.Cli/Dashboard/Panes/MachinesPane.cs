using System.Globalization;
using BuildPane.Cli.Machines;
using BuildPane.Core.Models;
using Spectre.Console;
using Spectre.Console.Rendering;

namespace BuildPane.Cli.Dashboard.Panes;

internal static class MachinesPane
{
    private const int StatusWidth = 13;

    public static IRenderable Render(DashboardSnapshot local, DashboardViewState view, int height, int width, DateTimeOffset now)
    {
        MachinesViewState machines = view.Machines;
        int available = Math.Max(1, height - (height >= 3 ? 2 : 1));
        int contentWidth = Math.Max(0, width - (height >= 3 && width >= 3 ? 2 : 0));
        int count = machines.Items.Count + 1;
        int selected = Math.Min(machines.Index, count - 1);
        string here = view.Machine ?? "this computer";
        bool hint = available >= 5;
        int room = Math.Max(1, available - (hint ? 1 : 0));
        List<PaneLine> details = room >= 7 ? Details(local, view, contentWidth, now) : [];
        // The list gets what it needs up to half of the room; the details of the selected machine get the rest.
        int rows = Math.Max(1, details.Count == 0 ? room : Math.Min(count, Math.Max(room / 2, room - details.Count - 1)));
        int start = Math.Max(0, Math.Min(selected - rows / 2, count - rows));
        int end = Math.Min(count, start + rows);
        int nameWidth = Math.Min(Math.Max(PaneContent.Cells(here), machines.Items.Select(item => PaneContent.Cells(item.Profile.Name)).DefaultIfEmpty().Max()), Math.Max(4, contentWidth / 3));
        var lines = new List<PaneLine>();
        for (int index = start; index < end; index++)
        {
            MachineState? item = index == 0 ? null : machines.Items[index - 1];
            lines.Add(item is null ? Row(here, view.Machine is null ? "Here" : "Connected", "●", Color.Lime, local, null, index == selected, nameWidth, contentWidth)
                : Row(item.Profile.Name, Status(item.Status), Icon(item.Status), StatusColor(item.Status), item.Snapshot, item.Message, index == selected, nameWidth, contentWidth));
        }
        if (details.Count > 0 && lines.Count < room) lines.Add(PaneLine.Text(""));
        lines.AddRange(details.Take(room - lines.Count));
        if (hint)
        {
            while (lines.Count < available - 1) lines.Add(PaneLine.Text(""));
            string enter = selected == 0 || machines.Selected?.Snapshot is not null ? "Enter show its runners" : "Enter try again now";
            string position = count > rows ? $"{start + 1}-{end} of {count} " : "";
            lines.Add(new(new Fragment($" ↑/↓ select  {enter}  Esc back", Color.Grey), new Fragment(position, Color.Grey, Right: true)));
        }
        return new PaneContent($"Machines ({count})", lines, height);
    }

    /// <summary>A stopped WSL distribution is a normal state, not a problem.</summary>
    internal static bool NeedsAttention(MachineState machine) => machine.Snapshot is { } snapshot
        ? snapshot.Alerts.Count > 0 || snapshot.Runners.Any(TabBar.NeedsAttention)
        : machine.Status is not (MachineStatus.Connecting or MachineStatus.Stopped);

    private static PaneLine Row(string name, string status, string icon, Color color, DashboardSnapshot? snapshot, string? message, bool selected, int nameWidth, int width)
    {
        string first = $" {Pad(PaneContent.Shorten(name, nameWidth), nameWidth)}";
        string state = $" {icon} {Pad(status, StatusWidth)}";
        int room = Math.Max(0, width - PaneContent.Cells(first + state) - 1);
        string load = snapshot?.Host is { } host && room >= 40 ? $"CPU {Display.Percent(host.CpuPercent),4}  RAM {Display.Memory(host),4}  " : "";
        string attention = snapshot is null ? "" : Attention(snapshot);
        string text = snapshot is null ? PaneContent.Shorten(message ?? "", room) : PaneContent.Shorten(load + Runners(snapshot), Math.Max(0, room - PaneContent.Cells(attention)));
        return new(new Fragment(selected ? ">" : " ", Color.Cyan1, true), new Fragment(first[1..], Color.White, selected), new Fragment(state, color),
            new Fragment(" " + text, snapshot is null ? Color.Grey : Color.White), new Fragment(PaneContent.Shorten(attention, room), Color.Yellow, true));
    }

    private static string Attention(DashboardSnapshot snapshot)
    {
        int count = snapshot.Runners.Count(runner => TabBar.NeedsAttention(runner) || snapshot.Alerts.Any(alert => alert.RunnerId == runner.RunnerId));
        return count == 0 ? "" : $"  !{count.ToString(CultureInfo.InvariantCulture)}";
    }

    private static string Runners(DashboardSnapshot snapshot)
    {
        if (snapshot.Runners.Count == 0) return "no runners";
        IEnumerable<string> states = snapshot.Runners.GroupBy(runner => Display.Status(runner.Status)).OrderByDescending(group => group.Count())
            .Select(group => $"{group.Count().ToString(CultureInfo.InvariantCulture)} {group.Key.ToLowerInvariant()}");
        return $"{snapshot.Runners.Count.ToString(CultureInfo.InvariantCulture)} {(snapshot.Runners.Count == 1 ? "runner" : "runners")}: {string.Join(", ", states)}";
    }

    private static List<PaneLine> Details(DashboardSnapshot local, DashboardViewState view, int width, DateTimeOffset now)
    {
        var lines = new List<PaneLine>();
        void Add(string text, Color? color = null, bool bold = false) => lines.Add(PaneLine.Text(PaneContent.Shorten(" " + text, width), color, bold));
        if (view.Machines.Selected is { } machine)
        {
            Add($"{machine.Profile.Name}  |  {(machine.Profile.Wsl is { } wsl ? "WSL " + wsl : "SSH " + machine.Profile.Ssh)}"
                + (machine.Snapshot is { } remote ? $"  |  BuildPane {remote.Version}{(machine.Profile.ViewOnly ? "  |  view only" : "")}" : ""), Color.White, true);
            foreach (string line in Wrap(machine.Message, Math.Max(1, width - 1)).Take(3)) Add(line, Color.Yellow);
            if (machine.Snapshot is null)
            {
                string seen = machine.LastSeen is { } last ? $"Last seen {Display.Relative(last, now)}. " : "";
                Add(seen + (machine.NextTry is { } next ? $"Next try in {Display.Duration(next - now)}." : "Trying now..."), Color.Grey);
            }
            else Add($"Live output: buildpane watch --machine {machine.Profile.Name}", Color.Grey);
            if (machine.Snapshot is { } snapshot) AddRunners(snapshot with { CapturedAt = now });
        }
        else
        {
            Add($"{view.Machine ?? "This computer"}  |  BuildPane {local.Version}", Color.White, true);
            AddRunners(local);
        }
        if (view.Machines.Problem is { } problem) foreach (string line in Wrap(problem, Math.Max(1, width - 1)).Take(3)) Add(line, Color.Yellow);
        else if (view.Machine is not null) Add("Run 'buildpane watch' without --machine to see your other machines.", Color.Grey);
        else if (view.Machines.Items.Count == 0) Add("To see other machines here, list them under \"machines\" in config.json.", Color.Grey);
        return lines;

        void AddRunners(DashboardSnapshot snapshot)
        {
            foreach (RunnerState runner in snapshot.Runners)
            {
                string job = runner.CurrentJob is { } active ? $"{active.JobName}  {Display.Duration(active.ElapsedAt(snapshot.CapturedAt))}" : runner.Message ?? runner.Target;
                string start = $" {Display.StatusIcon(runner.Status)} ";
                string id = PaneContent.Shorten(runner.RunnerId, width / 3);
                lines.Add(new(new Fragment(start, Display.StatusColor(runner.Status)), new Fragment(id, Color.White),
                    new Fragment(PaneContent.Shorten($"  {Display.Status(runner.Status)}  {job}", Math.Max(0, width - PaneContent.Cells(start + id))), Color.Grey)));
            }
        }
    }

    private static IEnumerable<string> Wrap(string? text, int width)
    {
        string line = "";
        foreach (string word in PaneContent.Clean(text).Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (line.Length > 0 && PaneContent.Cells(line) + 1 + PaneContent.Cells(word) > width) { yield return line; line = word; }
            else line = line.Length == 0 ? word : $"{line} {word}";
        }
        if (line.Length > 0) yield return line;
    }

    private static string Status(MachineStatus status) => status switch
    {
        MachineStatus.Stopped => "Not running",
        MachineStatus.NoDaemon => "No daemon",
        MachineStatus.NotInstalled => "Not installed",
        _ => status.ToString(),
    };

    private static string Icon(MachineStatus status) => status switch
    {
        MachineStatus.Connected => "●",
        MachineStatus.Connecting => "·",
        MachineStatus.Stopped => "○",
        _ => "✖",
    };

    private static Color StatusColor(MachineStatus status) => status switch
    {
        MachineStatus.Connected => Color.Lime,
        MachineStatus.Connecting or MachineStatus.Stopped => Color.Grey,
        MachineStatus.NoDaemon => Color.Yellow,
        _ => Color.Red,
    };

    private static string Pad(string text, int width) => text + new string(' ', Math.Max(0, width - PaneContent.Cells(text)));
}
