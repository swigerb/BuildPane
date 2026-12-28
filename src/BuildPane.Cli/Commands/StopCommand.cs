using BuildPane.Cli.Composition;
using BuildPane.Core.Abstractions;
using BuildPane.Core.Models;

namespace BuildPane.Cli.Commands;

public sealed class StopCommand(CommandOutput outputService, IRunnerBridge bridge, TimeProvider? time = null, IStartupManager? startup = null) : BuildPaneCommand<StopSettings>(outputService)
{
    protected override async Task<int> RunAsync(StopSettings settings, CancellationToken cancellationToken)
    {
        var connection = await DaemonConnection.ConnectAsync(bridge, time ?? TimeProvider.System, TimeSpan.FromSeconds(2), cancellationToken);
        if (connection.Status == BridgeConnectStatus.NotRunning)
        {
            if (OperatingSystem.IsLinux() && startup is not null)
            {
                StartupStatus? status = null;
                try { status = await startup.GetStatusAsync(cancellationToken); }
                catch (Exception error) when (!cancellationToken.IsCancellationRequested &&
                    error is TimeoutException or BuildPaneException or IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
                Output.Line(NotRunningMessage(status));
                return 0;
            }
            Output.Line(NotRunningMessage(null));
            return 0;
        }
        if (connection.Status != BridgeConnectStatus.Connected)
            throw new BuildPaneException(connection.Message ?? "Could not connect to the daemon.") { Code = ErrorCodes.Daemon };
        await using IDashboardSource source = connection.Source!;
        bool active = source.Current.Runners.Any(runner => runner.CurrentJob is { } job ? job.CompletedAt is null
            : runner.Status is RunnerStatus.Busy or RunnerStatus.Draining);
        Output.Line(!active ? "Stopping daemon." : settings.Force ? "Canceling active jobs." : "Waiting for active jobs to finish. Use 'buildpane stop --force' to cancel them.");
        var result = await source.SendAsync(new DashboardCommand(DashboardCommandKind.Shutdown, StopMode: settings.Force ? StopMode.CancelJobs : StopMode.Drain), cancellationToken);
        if (!result.Accepted) throw new BuildPaneException(result.Message ?? "Shutdown was not accepted.");
        Output.Line("Daemon stopped.");
        return 0;
    }

    internal static string NotRunningMessage(StartupStatus? startup) => startup?.WaitingForLocalWatch == true
        ? "No daemon is running; the startup service is waiting for a local watch to close. Close the watch to let the service take over."
        : "No daemon is running.";
}
