using BuildPane.Cli.Composition;
using BuildPane.Cli.Dashboard.Panes;
using BuildPane.Core.Abstractions;
using BuildPane.Core.Models;
using Spectre.Console;

namespace BuildPane.Cli.Commands;

public sealed class RunnerPauseCommand(CommandOutput output, IConfigStore config, IRunnerBridge bridge, TimeProvider time, ISupervisorLock supervisorLock) : BuildPaneCommand<RunnerPauseSettings>(output)
{
    protected override async Task<int> RunAsync(RunnerPauseSettings settings, CancellationToken cancellationToken) =>
        await RunnerPauseControl.RunAsync(Output, settings, config, bridge, time, supervisorLock, true, cancellationToken);
}

public sealed class RunnerResumeCommand(CommandOutput output, IConfigStore config, IRunnerBridge bridge, TimeProvider time, ISupervisorLock supervisorLock) : BuildPaneCommand<RunnerPauseSettings>(output)
{
    protected override async Task<int> RunAsync(RunnerPauseSettings settings, CancellationToken cancellationToken) =>
        await RunnerPauseControl.RunAsync(Output, settings, config, bridge, time, supervisorLock, false, cancellationToken);
}

internal static class RunnerPauseControl
{
    internal static async Task<int> RunAsync(CommandOutput output, RunnerPauseSettings settings, IConfigStore config, IRunnerBridge bridge, TimeProvider time, ISupervisorLock supervisorLock, bool pause, CancellationToken cancellationToken)
    {
        if (settings.All == settings.Runner is not null) throw new BuildPaneException("Pass the ID of a runner, or --all.") { Code = ErrorCodes.InvalidArgument };
        if (settings.All) return await ApplyAllAsync(output, settings.Yes, config, bridge, time, supervisorLock, pause, cancellationToken);
        RunnerActionOutput result = await ApplyAsync(config, bridge, time, supervisorLock, settings.Runner!, pause, cancellationToken);
        if (settings.Json) output.Json(result);
        else output.Line(result.Message!);
        return 0;
    }

    private static async Task<int> ApplyAllAsync(CommandOutput output, bool yes, IConfigStore config, IRunnerBridge bridge, TimeProvider time, ISupervisorLock supervisorLock, bool pause, CancellationToken cancellationToken)
    {
        string[] ids = [.. (await config.LoadAsync(cancellationToken)).Runners.Where(runner => runner.Enabled && runner.Paused != pause).Select(runner => runner.Id)];
        if (ids.Length == 0)
        {
            Report([], pause ? "No runner is left to pause." : "No runner is paused.");
            return 0;
        }
        var connection = await DaemonConnection.ConnectAsync(bridge, time, TimeSpan.FromSeconds(1), cancellationToken);
        if (connection.Status is not (BridgeConnectStatus.Connected or BridgeConnectStatus.NotRunning)) throw new BuildPaneException(connection.Message ?? "Could not connect to the daemon.") { Code = ErrorCodes.Daemon };
        await using IDashboardSource? source = connection.Source;
        if (!yes)
        {
            int jobs = pause ? source?.Current.Runners.Count(runner => ids.Contains(runner.RunnerId) && runner.CurrentJob is { CompletedAt: null }) ?? 0 : 0;
            string question = (pause ? "Pause " : "Resume ") + Display.Count(ids.Length, "runner") + (jobs > 0 ? $"? {Display.Count(jobs, "job")} will finish first." : pause && source is null && supervisorLock.IsHeld() ? "? Jobs that run now will finish first." : "?");
            if (!CommandHelpers.Interactive(output) || output.InputRedirected) throw new BuildPaneException("Pass --yes to answer: " + question) { Code = ErrorCodes.InputRequired };
            if (!await output.Console.ConfirmAsync(Markup.Escape(question), false, cancellationToken)) { output.Line("Nothing was changed."); return 0; }
        }
        await config.UpdateAsync(value => value with { Runners = [.. value.Runners.Select(runner => ids.Contains(runner.Id) ? runner with { Paused = pause } : runner)] }, cancellationToken);
        List<RunnerActionOutput> results = [];
        string? hold = null;
        foreach (string id in ids)
        {
            string? problem = null;
            if (source is not null)
            {
                DashboardCommandResult result = await source.SendAsync(new(pause ? DashboardCommandKind.PauseRunner : DashboardCommandKind.ResumeRunner, id), cancellationToken);
                if (result.Accepted) hold ??= result.Message;
                else problem = result.Message ?? "The daemon did not accept the command.";
            }
            results.Add(problem is not null ? new(id, "failed", problem) : new(id, (pause, source is null && supervisorLock.IsHeld()) switch { (true, true) => "pause_saved", (true, _) => "paused", (_, true) => "resume_saved", _ => "resumed" }, hold));
        }
        int failed = results.Count(result => result.Status == "failed");
        string summary = (pause ? "Paused " : "Resumed ") + (failed == 0 ? Display.Count(ids.Length, "runner") + "." : $"{ids.Length - failed} of {ids.Length} runners.");
        if (source is null && supervisorLock.IsHeld()) summary = "Saved for " + Display.Count(ids.Length, "runner") + "; local watch will apply it.";
        else if (hold is not null) summary += " They take no new jobs yet: " + hold;
        Report(results, summary);
        if (failed == 0) return 0;
        if (output.JsonMode) output.Failure(failed < ids.Length ? ErrorCodes.Partial : ErrorCodes.Daemon, summary);
        else foreach (RunnerActionOutput result in results.Where(result => result.Status == "failed")) output.ErrorLine($"{result.Runner}: {result.Message}");
        return 1;

        void Report(IReadOnlyList<RunnerActionOutput> runners, string message)
        {
            if (output.JsonMode) output.Json(new RunnerActionsOutput(runners));
            else output.Line(message);
        }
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

internal sealed record RunnerActionsOutput(IReadOnlyList<RunnerActionOutput> Runners);
