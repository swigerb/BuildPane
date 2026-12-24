using BuildPane.Core.Abstractions;

namespace BuildPane.Cli.Composition;

internal static class DaemonConnection
{
    internal static async Task<BridgeConnection> ConnectAsync(IRunnerBridge bridge, TimeProvider time, TimeSpan attempt, CancellationToken cancellationToken)
    {
        long started = time.GetTimestamp();
        TimeSpan budget = TimeSpan.FromSeconds(10);
        TimeSpan remaining = budget;
        bool unresponsive = false;
        while (true)
        {
            var connection = await bridge.ConnectAsync(remaining < attempt ? remaining : attempt, cancellationToken);
            if (connection.Status == BridgeConnectStatus.Unresponsive) unresponsive = true;
            else if (connection.Status != BridgeConnectStatus.Busy || !unresponsive) return connection;
            remaining = budget - time.GetElapsedTime(started);
            if (remaining <= TimeSpan.Zero) return connection;
            await Task.Delay(remaining < TimeSpan.FromMilliseconds(200) ? remaining : TimeSpan.FromMilliseconds(200), time, cancellationToken);
            remaining = budget - time.GetElapsedTime(started);
            if (remaining <= TimeSpan.Zero) return connection;
        }
    }
}
