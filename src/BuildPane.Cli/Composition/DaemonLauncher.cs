using BuildPane.Core.Abstractions;
using BuildPane.Core.Models;

namespace BuildPane.Cli.Composition;

public sealed class DaemonLauncher(IProcessRunner processes, IRunnerBridge bridge, ISupervisorLock supervisorLock, LaunchCommand launch)
{
    public async Task<BridgeConnection> EnsureAsync(CancellationToken cancellationToken)
    {
        var current = await bridge.ConnectAsync(TimeSpan.FromSeconds(1), cancellationToken);
        if (current.Status == BridgeConnectStatus.Connected) return current;
        if (current.Status is not (BridgeConnectStatus.NotRunning or BridgeConnectStatus.Unresponsive))
            throw new BuildPaneException(current.Message ?? "Could not connect to the daemon.");
        if (supervisorLock.IsHeld()) throw new BuildPaneException("Another BuildPane process is supervising this home; the daemon is not reachable.");
        if (current.Status == BridgeConnectStatus.Unresponsive) throw new BuildPaneException(current.Message ?? "The daemon did not answer.");
        processes.StartDetached(new ProcessSpec(launch.FileName, [.. launch.LeadingArguments, "daemon"]));
        for (int attempt = 0; attempt < 30; attempt++)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(200), cancellationToken);
            current = await bridge.ConnectAsync(TimeSpan.FromSeconds(1), cancellationToken);
            if (current.Status == BridgeConnectStatus.Connected) return current;
            if (current.Status is not (BridgeConnectStatus.NotRunning or BridgeConnectStatus.Unresponsive))
                throw new BuildPaneException(current.Message ?? "Could not connect to the daemon.");
        }
        throw new BuildPaneException("The daemon did not start. Run 'buildpane daemon' to see the error.");
    }
}
