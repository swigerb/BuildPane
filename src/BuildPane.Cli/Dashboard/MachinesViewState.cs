using BuildPane.Cli.Machines;
using BuildPane.Core.Models;

namespace BuildPane.Cli.Dashboard;

/// <summary>The other machines and the selection of the Machines tab. The machines themselves come from a monitor.</summary>
public sealed class MachinesViewState
{
    /// <summary>In the order of the configuration, which does not change while the dashboard is open.</summary>
    public IReadOnlyList<MachineState> Items { get; set; } = [];

    /// <summary>Why the configured machines could not be read.</summary>
    public string? Problem { get; set; }

    /// <summary>0 is this computer; the machines follow.</summary>
    public int Index { get; private set; }

    /// <summary>Null when this computer is selected.</summary>
    public MachineState? Selected => Index == 0 || Index > Items.Count ? null : Items[Index - 1];

    public void Move(int delta) => Index = Math.Clamp(Index + delta, 0, Items.Count);

    // The slash cannot occur in a runner ID or a machine name, so two machines may use the same IDs.
    internal static string RunnerId(string machine, string id) => $"{machine}/{id}";

    /// <summary>The machine of a runner in a combined list, and the runner's own ID there. Null for a runner of this computer.</summary>
    public (MachineState Machine, string Id)? Find(string? runnerId)
    {
        int slash = runnerId?.IndexOf('/', StringComparison.Ordinal) ?? -1;
        return slash > 0 && Items.FirstOrDefault(item => item.Profile.Name == runnerId![..slash]) is { } machine ? (machine, runnerId![(slash + 1)..]) : null;
    }

    /// <summary>Adds the runners of the connected machines, with the machine in front of their IDs.</summary>
    public DashboardSnapshot Combine(DashboardSnapshot local)
    {
        MachineState[] connected = [.. Items.Where(item => item.Snapshot is not null)];
        return connected.Length == 0 ? local : local with
        {
            Runners = [.. local.Runners, .. connected.SelectMany(item => item.Snapshot!.Runners.Select(runner => runner with { RunnerId = RunnerId(item.Profile.Name, runner.RunnerId) }))],
            Alerts = [.. local.Alerts, .. connected.SelectMany(item => item.Snapshot!.Alerts.Select(alert => alert with
            {
                RunnerId = alert.RunnerId is null ? null : RunnerId(item.Profile.Name, alert.RunnerId),
                Command = $"{alert.Command} on {item.Profile.Name}",
            }))],
        };
    }
}
