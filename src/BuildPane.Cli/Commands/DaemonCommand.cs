using BuildPane.Cli.Composition;
using BuildPane.Cli.Dashboard;
using BuildPane.Core.Abstractions;
using BuildPane.Core.Models;
using Spectre.Console.Cli;

namespace BuildPane.Cli.Commands;

public sealed class DaemonCommand(CommandOutput outputService, IRunnerBridge bridge, SupervisionHost host, ILogHub log, bool? service = null) : BuildPaneCommand<WatchSettings>(outputService)
{
    protected override async Task<int> RunAsync(WatchSettings settings, CancellationToken cancellationToken)
    {
        var current = await bridge.ConnectAsync(TimeSpan.FromSeconds(1), cancellationToken);
        if (current.Status == BridgeConnectStatus.Connected)
        {
            await using IDashboardSource existing = current.Source!;
            bool managed = service ?? Environment.GetEnvironmentVariable("BUILDPANE_SERVICE") == "1";
            if (!managed)
                throw new BuildPaneException("A daemon is already running.");
            string? reason = await existing.Completion.WaitAsync(cancellationToken);
            if (reason is not null && reason != "The daemon is shutting down.") throw new BuildPaneException(reason);
            return 0;
        }
        if (current.Status is not (BridgeConnectStatus.NotRunning or BridgeConnectStatus.Unresponsive))
            throw new BuildPaneException(current.Message ?? "Could not connect to the daemon.");
        try
        {
            await host.RunAsync(async (source, token) =>
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(token);
            Task server = bridge.ServeAsync(source, linked.Token);
            Task stream = new PlainTextStreamer(Output.Writer, source, settings.Json).RunAsync(linked.Token);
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
            }
        }, cancellationToken);
        }
        catch (Exception error) when (error is BuildPaneException or IOException or UnauthorizedAccessException)
        {
            log.Publish(null, LogSource.BuildPane, LogSeverity.Error, error.Message);
            throw;
        }
        return 0;
    }
}
