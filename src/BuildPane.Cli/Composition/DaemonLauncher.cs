using BuildPane.Core.Abstractions;
using BuildPane.Core.Models;
using BuildPane.Platform.Ipc;

namespace BuildPane.Cli.Composition;

public sealed class DaemonLauncher(IProcessRunner processes, IRunnerBridge bridge, ISupervisorLock supervisorLock, LaunchCommand launch, TimeProvider? time = null, IAppPaths? paths = null)
{
    private readonly TimeProvider time = time ?? TimeProvider.System;

    public async Task<BridgeConnection> EnsureAsync(CancellationToken cancellationToken)
    {
        if (paths is not null && RunnerBridge.SocketPathProblem(paths.RuntimeDirectory) is { } problem) throw new BuildPaneException(problem);
        var current = await DaemonConnection.ConnectAsync(bridge, time, TimeSpan.FromSeconds(1), cancellationToken);
        if (current.Status == BridgeConnectStatus.Connected) return current;
        if (current.Status is not (BridgeConnectStatus.NotRunning or BridgeConnectStatus.Unresponsive))
            throw new BuildPaneException(current.Message ?? "Could not connect to the daemon.") { Code = ErrorCodes.Daemon };
        if (supervisorLock.IsHeld()) throw new BuildPaneException("Another BuildPane process is supervising this home; the daemon is not reachable.") { Code = ErrorCodes.Daemon };
        if (current.Status == BridgeConnectStatus.Unresponsive) throw new BuildPaneException(current.Message ?? "The daemon did not answer.") { Code = ErrorCodes.Daemon };
        processes.StartDetached(Detached(launch));
        for (int attempt = 0; attempt < 30; attempt++)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(200), time, cancellationToken);
            current = await DaemonConnection.ConnectAsync(bridge, time, TimeSpan.FromSeconds(1), cancellationToken);
            if (current.Status == BridgeConnectStatus.Connected) return current;
            if (current.Status is not (BridgeConnectStatus.NotRunning or BridgeConnectStatus.Unresponsive))
                throw new BuildPaneException(current.Message ?? "Could not connect to the daemon.") { Code = ErrorCodes.Daemon };
            if (current.Status == BridgeConnectStatus.Unresponsive) break;
        }
        throw new BuildPaneException(current.Status == BridgeConnectStatus.Unresponsive && !string.IsNullOrWhiteSpace(current.Message)
            ? current.Message : "The daemon did not start. Run 'buildpane daemon' to see the error.") { Code = ErrorCodes.Daemon };
    }

    internal static ProcessSpec Detached(LaunchCommand launch)
    {
        if (OperatingSystem.IsWindows())
        {
            string[] arguments = [launch.FileName, .. launch.LeadingArguments, "daemon"];
            string command = string.Join(" ", arguments.Select(value => "\"" + value + "\""));
            return new(Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe", ["/d", "/s", "/c", "%BUILDPANE_DAEMON_COMMAND% >nul 2>&1"])
                { Environment = new Dictionary<string, string?> { ["BUILDPANE_DAEMON_COMMAND"] = command } };
        }
        return new("/bin/sh", ["-c", "exec \"$@\" >/dev/null 2>&1", "buildpane", launch.FileName, .. launch.LeadingArguments, "daemon"]);
    }
}
