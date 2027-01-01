using BuildPane.Cli.Composition;
using BuildPane.Cli.Dashboard;
using BuildPane.Cli.Machines;
using BuildPane.Core.Abstractions;
using BuildPane.Core.Models;
using Spectre.Console.Cli;

namespace BuildPane.Cli.Commands;

public sealed class WatchCommand(CommandOutput outputService, IRunnerBridge bridge, SupervisionHost host, IKeyReader keys, TimeProvider time,
    ShutdownSignals signals, IConfigStore? config = null, IRunHistoryStore? history = null, RerunService? rerun = null, BuildsAccess? builds = null, IMachineConnector? connector = null, IJobLogStore? jobLogs = null, IUpdateChecker? updates = null) : BuildPaneCommand<DashboardSettings>(outputService)
{
    protected override async Task<int> RunAsync(DashboardSettings settings, CancellationToken cancellationToken)
    {
        if (settings.Skill) { Output.Writer.Write(AgentGuide.Text); return 0; }
        if (settings.Machine is not null)
        {
            await using MachineSource other = await ConnectAsync(settings.Machine, settings.Json, cancellationToken);
            await DisplayAsync(Output, other, settings, keys, time, cancellationToken, config, machine: other.Machine);
            return 0;
        }
        var connection = await DaemonConnection.ConnectAsync(bridge, time, TimeSpan.FromSeconds(1), cancellationToken);
        if (connection.Status == BridgeConnectStatus.Connected)
        {
            await using IDashboardSource source = connection.Source!;
            await DisplayAsync(Output, source, settings, keys, time, cancellationToken, config, history, rerun, builds, connector, jobLogs: jobLogs, updates: updates);
            return 0;
        }
        if (connection.Status is not (BridgeConnectStatus.NotRunning or BridgeConnectStatus.Unresponsive))
            throw new BuildPaneException(connection.Message ?? "Could not connect to the daemon.") { Code = ErrorCodes.Daemon };
        using var notice = cancellationToken.Register(() =>
        {
            if (settings.NoTui && !settings.Json)
                Output.ErrorLine("Draining; waiting for active jobs. Press Ctrl+C again to cancel them.");
        });
        using var force = signals.Token.Register(() =>
        {
            if (settings.NoTui && !settings.Json) Output.ErrorLine("Canceling active jobs.");
        });
        await host.RunAsync((source, token) => DisplayAsync(Output, source, settings, keys, time, token, config, history, rerun, builds, connector, jobLogs: jobLogs, updates: updates), cancellationToken);
        return 0;
    }

    private async Task<MachineSource> ConnectAsync(string name, bool json, CancellationToken cancellationToken)
    {
        IReadOnlyList<MachineProfile> machines = config is null ? [] : (await config.LoadAsync(cancellationToken)).Machines;
        MachineProfile machine = machines.FirstOrDefault(item => item.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
            ?? throw new BuildPaneException($"No machine is named '{name}'. " + (machines.Count == 0 ? "List it under \"machines\" in config.json first."
                : $"config.json has: {string.Join(", ", machines.Select(item => item.Name))}.")) { Code = ErrorCodes.NotFound };
        if (!json && CommandHelpers.Interactive(Output)) Output.ErrorLine($"Connecting to {machine.Name}...");
        MachineConnection connection = await connector!.ConnectAsync(machine, cancellationToken);
        return connection.Source is { } source ? new(source, machine)
            : throw new BuildPaneException($"Could not connect to {machine.Name}: {connection.Message}") { Code = ErrorCodes.Daemon };
    }

    internal static async Task DisplayAsync(CommandOutput output, IDashboardSource source, WatchSettings settings, IKeyReader keys, TimeProvider time, CancellationToken cancellationToken, IConfigStore? config = null,
        IRunHistoryStore? history = null, RerunService? rerun = null, BuildsAccess? builds = null, IMachineConnector? connector = null, MachineProfile? machine = null, IJobLogStore? jobLogs = null, IUpdateChecker? updates = null)
    {
        string? reason;
        if (settings.NoTui || settings.Json || !CommandHelpers.Interactive(output))
        {
            if (!settings.Json && source.Current.Runners.Count == 0)
                output.Line("No runners configured. Run 'buildpane init' to add one.");
            reason = await new PlainTextStreamer(output.Writer, source, settings.Json).RunAsync(cancellationToken);
        }
        else
        {
            int logBufferLines = 2000;
            MinuteMultipliers? multipliers = null;
            NotificationSettings? notifications = null;
            ColorTheme theme = ColorTheme.Auto;
            MachinesAccess machines = new(Name: machine?.Name, ViewOnly: machine?.ViewOnly == true);
            if (config is not null)
            {
                try
                {
                    BuildPaneConfig configured = await config.LoadAsync(cancellationToken);
                    logBufferLines = configured.Settings.LogBufferLines;
                    multipliers = configured.Settings.MinuteMultipliers;
                    notifications = configured.Notifications;
                    theme = configured.Settings.Theme;
                    if (machine is null && connector is not null && configured.Machines.Count > 0) machines = new(new(configured.Machines, connector, time));
                }
                catch (ConfigException exception) when (source.Mode == DashboardMode.Attached) { if (machine is null) machines = new(Problem: exception.Message); }
            }
            if (output.OutputRedirected) notifications = null;
            else if (settings.Notify) notifications = (notifications ?? new()) with { OnComplete = true };
            (Palette palette, keys) = await TerminalBackground.PaletteAsync(output, keys, theme, cancellationToken);
            try { reason = await new DashboardApp(output.Console, source, keys, time, logBufferLines, multipliers, notifications, history, rerun, builds, palette, machines, jobLogs, updates).RunAsync(cancellationToken); }
            catch (IOException)
            {
                if (source.Mode == DashboardMode.Attached) return;
                reason = await source.Completion.WaitAsync(cancellationToken);
            }
        }
        if (reason is not null) output.ErrorLine(reason);
    }
}
