using BuildPane.Cli.Composition;
using BuildPane.Cli.Dashboard;
using BuildPane.Core.Abstractions;
using BuildPane.Core.Ipc;
using BuildPane.Core.Models;
using BuildPane.Platform.Ipc;
using Spectre.Console.Cli;

namespace BuildPane.Cli.Commands;

public sealed class DaemonCommand(CommandOutput outputService, IRunnerBridge bridge, SupervisionHost host, ILogHub log, bool? service = null, IAppPaths? paths = null, DesktopNotifier? notifier = null) : BuildPaneCommand<WatchSettings>(outputService)
{
    internal const int ConfigurationExitCode = 78;

    protected override async Task<int> RunAsync(WatchSettings settings, CancellationToken cancellationToken)
    {
        if (paths is not null && RunnerBridge.SocketPathProblem(paths.RuntimeDirectory) is { } problem) throw new BuildPaneException(problem);
        bool managed = service ?? Environment.GetEnvironmentVariable("BUILDPANE_SERVICE") == "1";
        var current = await bridge.ConnectAsync(TimeSpan.FromSeconds(1), cancellationToken);
        if (current.Status == BridgeConnectStatus.Connected)
        {
            await using IDashboardSource existing = current.Source!;
            if (!managed)
                throw new BuildPaneException("A daemon is already running.") { Code = ErrorCodes.Daemon };
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            Task drain = DrainLogsAsync(existing, linked.Token);
            try
            {
                string? reason = await existing.Completion.WaitAsync(cancellationToken);
                if (reason != BridgeProtocol.ShutdownReason) throw new BuildPaneException(string.IsNullOrWhiteSpace(reason) ? BridgeProtocol.FailureReason : reason) { Code = ErrorCodes.Daemon };
            }
            finally
            {
                await linked.CancelAsync();
                try { await drain; }
                catch (OperationCanceledException) when (linked.IsCancellationRequested) { }
            }
            return 0;
        }
        if (current.Status is not (BridgeConnectStatus.NotRunning or BridgeConnectStatus.Unresponsive))
            throw new BuildPaneException(current.Message ?? "Could not connect to the daemon.") { Code = ErrorCodes.Daemon };
        try
        {
            await host.RunAsync(async (source, token) =>
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(token);
            Task server = bridge.ServeAsync(source, linked.Token);
            Task stream = new PlainTextStreamer(Output.Writer, source, settings.Json).RunAsync(linked.Token);
            Task notifications = notifier?.RunAsync(linked.Token) ?? Task.CompletedTask;
            try
            {
                log.Publish(null, LogSource.BuildPane, LogSeverity.Info, "Daemon started.");
                await Task.WhenAny(server, stream);
                if (server.IsFaulted) await server;
                if (stream.IsFaulted) await stream;
            }
            finally
            {
                await linked.CancelAsync();
                try { await Task.WhenAll(server, stream); }
                catch (OperationCanceledException) when (linked.IsCancellationRequested) { }
                finally { await notifications; }
            }
        }, cancellationToken);
        }
        catch (ConfigException error)
        {
            log.Publish(null, LogSource.BuildPane, LogSeverity.Error, error.Message);
            Output.Failure(error.Code, error.Message);
            if (!managed) return 1;
            // launchd has no exit-status exclusions; zero is the only non-restarting exit.
            return OperatingSystem.IsMacOS() ? 0 : ConfigurationExitCode;
        }
        catch (Exception error) when (error is BuildPaneException or IOException or UnauthorizedAccessException)
        {
            log.Publish(null, LogSource.BuildPane, LogSeverity.Error, error.Message);
            throw;
        }
        return 0;
    }

    private static async Task DrainLogsAsync(IDashboardSource source, CancellationToken cancellationToken)
    {
        try
        {
            await foreach (LogEntry _ in source.ReadLogsAsync(cancellationToken)) { }
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException)
        {
            // Completion reports connection loss; log draining must not mask it.
        }
    }
}
