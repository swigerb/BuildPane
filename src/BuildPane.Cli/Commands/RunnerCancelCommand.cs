using BuildPane.Cli.Composition;
using BuildPane.Core.Abstractions;
using BuildPane.Core.Models;
using Spectre.Console;

namespace BuildPane.Cli.Commands;

public sealed class RunnerCancelCommand(CommandOutput output, IConfigStore config, IRunnerBridge bridge, TimeProvider time, ISupervisorLock supervisorLock) : BuildPaneCommand<RunnerCancelSettings>(output)
{
    protected override async Task<int> RunAsync(RunnerCancelSettings settings, CancellationToken cancellationToken)
    {
        BuildPaneConfig configuration = await config.LoadAsync(cancellationToken);
        bool configured = configuration.Runners.Any(runner => runner.Id == settings.Runner);
        var connection = await DaemonConnection.ConnectAsync(bridge, time, TimeSpan.FromSeconds(1), cancellationToken);
        if (connection.Status == BridgeConnectStatus.NotRunning)
        {
            if (!configured) throw new BuildPaneException("Unknown runner.") { Code = ErrorCodes.NotFound };
            if (supervisorLock.IsHeld()) throw new BuildPaneException("A local watch is supervising the runners; press C there to cancel a job.") { Code = ErrorCodes.Daemon };
            Report("no_job", $"No active job on {settings.Runner}; no daemon is running.");
            return 0;
        }
        if (connection.Status != BridgeConnectStatus.Connected) throw new BuildPaneException(connection.Message ?? "Could not connect to the daemon.") { Code = ErrorCodes.Daemon };
        await using IDashboardSource source = connection.Source!;
        // A runner that was taken out of the configuration still finishes its job.
        RunnerState? state = source.Current.Runners.FirstOrDefault(runner => runner.RunnerId == settings.Runner);
        if (state is null && !configured) throw new BuildPaneException("Unknown runner.") { Code = ErrorCodes.NotFound };
        if (state?.CurrentJob is not { CompletedAt: null } job)
        {
            Report("no_job", $"No active job on {settings.Runner}.");
            return 0;
        }
        string name = $"job '{CommandHelpers.Clean(job.JobName)}' on {settings.Runner}";
        if (!settings.Yes)
        {
            if (!CommandHelpers.Interactive(Output) || Output.InputRedirected) throw new BuildPaneException($"Pass --yes to cancel {name} without a prompt.") { Code = ErrorCodes.InputRequired };
            if (!await Output.Console.ConfirmAsync(Markup.Escape($"Cancel {name}?"), false, cancellationToken))
            {
                Output.Line("Nothing was canceled.");
                return 0;
            }
        }
        DashboardCommandResult result = await source.SendAsync(new(DashboardCommandKind.CancelJob, settings.Runner, JobId: job.Id), cancellationToken);
        if (!result.Accepted) throw new BuildPaneException(result.Message ?? "The daemon did not accept the command.") { Code = ErrorCodes.Daemon };
        Report("canceling", $"Canceling {name}.");
        return 0;

        void Report(string status, string message)
        {
            if (settings.Json) Output.Json(new RunnerActionOutput(settings.Runner, status, message));
            else Output.Line(message);
        }
    }
}
