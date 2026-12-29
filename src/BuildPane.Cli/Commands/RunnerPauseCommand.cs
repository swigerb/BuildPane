using BuildPane.Cli.Composition;
using BuildPane.Core.Abstractions;
using BuildPane.Core.Models;

namespace BuildPane.Cli.Commands;

public sealed class RunnerPauseCommand(CommandOutput output, IConfigStore config, IRunnerBridge bridge, TimeProvider time, ISupervisorLock supervisorLock) : BuildPaneCommand<RunnerIdSettings>(output)
{
    protected override async Task<int> RunAsync(RunnerIdSettings settings, CancellationToken cancellationToken)
    {
        RunnerPauseControl.Report(Output, settings, await RunnerPauseControl.ApplyAsync(config, bridge, time, supervisorLock, settings.Runner, true, cancellationToken));
        return 0;
    }
}

public sealed class RunnerResumeCommand(CommandOutput output, IConfigStore config, IRunnerBridge bridge, TimeProvider time, ISupervisorLock supervisorLock) : BuildPaneCommand<RunnerIdSettings>(output)
{
    protected override async Task<int> RunAsync(RunnerIdSettings settings, CancellationToken cancellationToken)
    {
        RunnerPauseControl.Report(Output, settings, await RunnerPauseControl.ApplyAsync(config, bridge, time, supervisorLock, settings.Runner, false, cancellationToken));
        return 0;
    }
}

internal static class RunnerPauseControl
{
    internal static void Report(CommandOutput output, RunnerIdSettings settings, RunnerActionOutput result)
    {
        if (settings.Json) output.Json(result);
        else output.Line(result.Message!);
    }

    internal static async Task<RunnerActionOutput> ApplyAsync(IConfigStore config, IRunnerBridge bridge, TimeProvider time, ISupervisorLock supervisorLock, string id, bool pause, CancellationToken cancellationToken)
    {
        BuildPaneConfig configuration = await config.LoadAsync(cancellationToken);
        if (!configuration.Runners.Any(runner => runner.Id == id)) throw new BuildPaneException("Unknown runner.") { Code = ErrorCodes.NotFound };
        await config.UpdateAsync(value => value with { Runners = value.Runners.Select(runner => runner.Id == id ? runner with { Paused = pause } : runner).ToArray() }, cancellationToken);
        string? hold = null;
        var connection = await DaemonConnection.ConnectAsync(bridge, time, TimeSpan.FromSeconds(1), cancellationToken);
        if (connection.Status == BridgeConnectStatus.Connected)
        {
            await using IDashboardSource source = connection.Source!;
            DashboardCommandResult result = await source.SendAsync(new(pause ? DashboardCommandKind.PauseRunner : DashboardCommandKind.ResumeRunner, id), cancellationToken);
            if (!result.Accepted) throw new BuildPaneException(result.Message ?? "The daemon did not accept the command.") { Code = ErrorCodes.Daemon };
            hold = result.Message;
        }
        else if (connection.Status != BridgeConnectStatus.NotRunning) throw new BuildPaneException(connection.Message ?? "Could not connect to the daemon.") { Code = ErrorCodes.Daemon };
        // A local watch follows the file, a few seconds later.
        if (connection.Status != BridgeConnectStatus.Connected && supervisorLock.IsHeld())
            return pause ? new(id, "pause_saved", "Pause saved; local watch will apply it.") : new(id, "resume_saved", "Resume saved; local watch will apply it.");
        return pause ? new(id, "paused", "Runner paused.") : new(id, "resumed", hold is null ? "Runner resumed." : "Runner resumed. It takes no new jobs yet: " + hold);
    }
}
