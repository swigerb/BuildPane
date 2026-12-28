namespace BuildPane.Cli.Dashboard;

public enum DashboardTab
{
    Overview,
    Runners,
    Builds,
    History,
    Machines,
}

internal sealed record DashboardTabInfo(DashboardTab Tab, string Name, string ShortName);

internal static class DashboardTabs
{
    /// <summary>In enum order, which is also the order on screen and of the number keys.</summary>
    public static IReadOnlyList<DashboardTabInfo> All { get; } =
    [
        new(DashboardTab.Overview, "Overview", "View"),
        new(DashboardTab.Runners, "Runners", "Run"),
        new(DashboardTab.Builds, "Builds", "Bld"),
        new(DashboardTab.History, "History", "Hist"),
        new(DashboardTab.Machines, "Machines", "Mach"),
    ];

    public static DashboardTab? ForKey(char key)
    {
        int index = key - '1';
        return index >= 0 && index < All.Count ? All[index].Tab : null;
    }
}
