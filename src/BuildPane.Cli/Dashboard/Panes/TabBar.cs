using System.Globalization;
using BuildPane.Core.Models;
using Spectre.Console;
using Spectre.Console.Rendering;

namespace BuildPane.Cli.Dashboard.Panes;

internal static class TabBar
{
    private enum NameLength { Full, Short, ActiveOnly, None }

    public static IRenderable Render(DashboardSnapshot snapshot, DashboardTab active, int width, MachinesViewState? machines = null)
    {
        List<Fragment> parts = [];
        foreach (NameLength length in Enum.GetValues<NameLength>())
        {
            parts = Parts(snapshot, active, length, machines);
            if (Cells(parts) <= width) break;
        }
        const string hint = "[Tab] next ";
        if (Cells(parts) + hint.Length + 1 <= width) parts.Add(new Fragment(hint, Color.Grey, Right: true));
        return new PaneContent("", [new PaneLine(parts.ToArray())], 1, false);
    }

    /// <summary>How many things in a tab need the user, shown as a badge on it.</summary>
    internal static int Attention(DashboardSnapshot snapshot, DashboardTab tab, MachinesViewState? machines = null) => tab switch
    {
        DashboardTab.Runners => snapshot.Runners.Count(runner => NeedsAttention(runner) || snapshot.Alerts.Any(alert => alert.RunnerId == runner.RunnerId)),
        DashboardTab.Builds => snapshot.Alerts.Count(BuildsPane.IsQueued),
        DashboardTab.Machines => machines is null ? 0 : machines.Items.Count(MachinesPane.NeedsAttention) + (machines.Problem is null ? 0 : 1),
        _ => 0,
    };

    internal static bool NeedsAttention(RunnerState runner) =>
        runner.Status is RunnerStatus.BackingOff or RunnerStatus.NeedsRegistration or RunnerStatus.Faulted;

    private static List<Fragment> Parts(DashboardSnapshot snapshot, DashboardTab active, NameLength length, MachinesViewState? machines)
    {
        var parts = new List<Fragment>();
        for (int index = 0; index < DashboardTabs.All.Count; index++)
        {
            DashboardTabInfo tab = DashboardTabs.All[index];
            bool selected = tab.Tab == active;
            Color color = selected ? Color.Cyan1 : Color.Grey;
            string name = length switch
            {
                NameLength.Full => " " + tab.Name,
                NameLength.Short => " " + tab.ShortName,
                NameLength.ActiveOnly when selected => " " + tab.ShortName,
                _ => "",
            };
            // The brackets mark the active tab for terminals without color.
            parts.Add(new Fragment((selected ? "[" : " ") + (index + 1).ToString(CultureInfo.InvariantCulture) + name, color, selected));
            int attention = Attention(snapshot, tab.Tab, machines);
            if (attention > 0) parts.Add(new Fragment($" !{attention.ToString(CultureInfo.InvariantCulture)}", Color.Yellow, true));
            parts.Add(new Fragment(selected ? "]" : " ", color, selected));
        }
        return parts;
    }

    private static int Cells(IEnumerable<Fragment> parts) => parts.Sum(part => PaneContent.Cells(part.Text));
}
