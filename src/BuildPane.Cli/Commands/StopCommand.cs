using BuildPane.Cli.Composition;
using BuildPane.Core.Abstractions;
using BuildPane.Core.Models;

namespace BuildPane.Cli.Commands;

public sealed class StopCommand(CommandOutput outputService, IRunnerBridge bridge) : BuildPaneCommand<StopSettings>(outputService)
{
    protected override async Task<int> RunAsync(StopSettings settings, CancellationToken cancellationToken)
    {
        var connection = await bridge.ConnectAsync(TimeSpan.FromSeconds(2), cancellationToken);
        if (connection.Status == BridgeConnectStatus.NotRunning)
        {
            Output.Line("No daemon is running.");
            return 0;
        }
        if (connection.Status != BridgeConnectStatus.Connected)
            throw new BuildPaneException(connection.Message ?? "Could not connect to the daemon.");
        await using IDashboardSource source = connection.Source!;
        var result = await source.SendAsync(new DashboardCommand(DashboardCommandKind.Shutdown, StopMode: settings.Force ? StopMode.CancelJobs : StopMode.Drain), cancellationToken);
        if (!result.Accepted) throw new BuildPaneException(result.Message ?? "Shutdown was not accepted.");
        Output.Line(settings.Force ? "Daemon shutdown requested; active jobs will be canceled." :
            "Daemon shutdown requested; waiting for active jobs to finish. Use 'buildpane stop --force' to cancel them.");
        return 0;
    }
}
