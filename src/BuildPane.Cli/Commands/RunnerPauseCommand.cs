using BuildPane.Cli.Composition;
using BuildPane.Core.Abstractions;
using BuildPane.Core.Models;

namespace BuildPane.Cli.Commands;

public sealed class RunnerPauseCommand(CommandOutput output, IConfigStore config, IRunnerBridge bridge, TimeProvider time, ISupervisorLock supervisorLock) : BuildPaneCommand<RunnerIdSettings>(output)
{
    protected override async Task<int> RunAsync(RunnerIdSettings settings, CancellationToken cancellationToken)
    {
        Output.Line(await RunnerPauseControl.ApplyAsync(config, bridge, time, supervisorLock, settings.Runner, true, cancellationToken));
        return 0;
    }
}

public sealed class RunnerResumeCommand(CommandOutput output, IConfigStore config, IRunnerBridge bridge, TimeProvider time, ISupervisorLock supervisorLock) : BuildPaneCommand<RunnerIdSettings>(output)
{
    protected override async Task<int> RunAsync(RunnerIdSettings settings, CancellationToken cancellationToken)
    {
        Output.Line(await RunnerPauseControl.ApplyAsync(config, bridge, time, supervisorLock, settings.Runner, false, cancellationToken));
        return 0;
    }
}

internal static class RunnerPauseControl
{
    /// <returns>What happened, for the user.</returns>
    internal static async Task<string> ApplyAsync(IConfigStore config, IRunnerBridge bridge, TimeProvider time, ISupervisorLock supervisorLock, string id, bool pause, CancellationToken cancellationToken)
    {
        BuildPaneConfig configuration = await config.LoadAsync(cancellationToken);
        if (!configuration.Runners.Any(runner => runner.Id == id)) throw new BuildPaneException("Unknown runner.");
        await config.UpdateAsync(value => value with { Runners = value.Runners.Select(runner => runner.Id == id ? runner with { Paused = pause } : runner).ToArray() }, cancellationToken);
        var connection = await DaemonConnection.ConnectAsync(bridge, time, TimeSpan.FromSeconds(1), cancellationToken);
        if (connection.Status == BridgeConnectStatus.Connected)
        {
            await using IDashboardSource source = connection.Source!;
            DashboardCommandResult result = await source.SendAsync(new(pause ? DashboardCommandKind.PauseRunner : DashboardCommandKind.ResumeRunner, id), cancellationToken);
            if (!result.Accepted) throw new BuildPaneException(result.Message ?? "The daemon did not accept the command.");
        }
        else if (connection.Status != BridgeConnectStatus.NotRunning) throw new BuildPaneException(connection.Message ?? "Could not connect to the daemon.");
        return pause ? connection.Status != BridgeConnectStatus.Connected && supervisorLock.IsHeld() ? "Pause saved; local watch will apply it." : "Runner paused." :
            connection.Status != BridgeConnectStatus.Connected && supervisorLock.IsHeld() ? "Resume saved; local watch will apply it." : "Runner resumed.";
    }
}
