using BuildPane.Cli.Composition;
using BuildPane.Cli.Dashboard;
using BuildPane.Core.Abstractions;
using BuildPane.Core.Models;
using Spectre.Console.Cli;

namespace BuildPane.Cli.Commands;

public sealed class WatchCommand(CommandOutput outputService, IRunnerBridge bridge, SupervisionHost host, IKeyReader keys, TimeProvider time) : BuildPaneCommand<WatchSettings>(outputService)
{
    protected override async Task<int> RunAsync(WatchSettings settings, CancellationToken cancellationToken)
    {
        var connection = await bridge.ConnectAsync(TimeSpan.FromSeconds(1), cancellationToken);
        if (connection.Status == BridgeConnectStatus.Connected)
        {
            await using IDashboardSource source = connection.Source!;
            await DisplayAsync(Output, source, settings, keys, time, cancellationToken);
            return 0;
        }
        if (connection.Status is not (BridgeConnectStatus.NotRunning or BridgeConnectStatus.Unresponsive))
            throw new BuildPaneException(connection.Message ?? "Could not connect to the daemon.");
        await host.RunAsync((source, token) => DisplayAsync(Output, source, settings, keys, time, token), cancellationToken);
        return 0;
    }

    internal static async Task DisplayAsync(CommandOutput output, IDashboardSource source, WatchSettings settings, IKeyReader keys, TimeProvider time, CancellationToken cancellationToken)
    {
        string? reason;
        if (settings.NoTui || settings.Json || !CommandHelpers.Interactive(output))
            reason = await new PlainTextStreamer(output.Writer, source, settings.Json).RunAsync(cancellationToken);
        else
            reason = await new DashboardApp(output.Console, source, keys, time).RunAsync(cancellationToken);
        if (reason is not null) output.ErrorLine(reason);
    }
}
