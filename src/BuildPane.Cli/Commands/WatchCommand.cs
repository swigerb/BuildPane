using BuildPane.Cli.Composition;
using BuildPane.Cli.Dashboard;
using BuildPane.Core.Abstractions;
using BuildPane.Core.Models;
using Spectre.Console.Cli;

namespace BuildPane.Cli.Commands;

public sealed class WatchCommand(CommandOutput outputService, IRunnerBridge bridge, SupervisionHost host, IKeyReader keys, TimeProvider time,
    ShutdownSignals signals, IConfigStore? config = null) : BuildPaneCommand<WatchSettings>(outputService)
{
    protected override async Task<int> RunAsync(WatchSettings settings, CancellationToken cancellationToken)
    {
        var connection = await DaemonConnection.ConnectAsync(bridge, time, TimeSpan.FromSeconds(1), cancellationToken);
        if (connection.Status == BridgeConnectStatus.Connected)
        {
            await using IDashboardSource source = connection.Source!;
            await DisplayAsync(Output, source, settings, keys, time, cancellationToken, config);
            return 0;
        }
        if (connection.Status is not (BridgeConnectStatus.NotRunning or BridgeConnectStatus.Unresponsive))
            throw new BuildPaneException(connection.Message ?? "Could not connect to the daemon.");
        using var notice = cancellationToken.Register(() =>
        {
            if (settings.NoTui && !settings.Json)
                Output.ErrorLine("Draining; waiting for active jobs. Press Ctrl+C again to cancel them.");
        });
        using var force = signals.Token.Register(() =>
        {
            if (settings.NoTui && !settings.Json) Output.ErrorLine("Canceling active jobs.");
        });
        await host.RunAsync((source, token) => DisplayAsync(Output, source, settings, keys, time, token, config), cancellationToken);
        return 0;
    }

    internal static async Task DisplayAsync(CommandOutput output, IDashboardSource source, WatchSettings settings, IKeyReader keys, TimeProvider time, CancellationToken cancellationToken, IConfigStore? config = null)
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
            if (config is not null)
            {
                try
                {
                    BuildPaneSettings configured = (await config.LoadAsync(cancellationToken)).Settings;
                    logBufferLines = configured.LogBufferLines;
                    multipliers = configured.MinuteMultipliers;
                }
                catch (ConfigException) when (source.Mode == DashboardMode.Attached) { }
            }
            try { reason = await new DashboardApp(output.Console, source, keys, time, logBufferLines, multipliers).RunAsync(cancellationToken); }
            catch (IOException)
            {
                if (source.Mode == DashboardMode.Attached) return;
                reason = await source.Completion.WaitAsync(cancellationToken);
            }
        }
        if (reason is not null) output.ErrorLine(reason);
    }
}
