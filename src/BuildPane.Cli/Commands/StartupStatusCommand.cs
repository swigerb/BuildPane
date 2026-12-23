using BuildPane.Cli.Composition;
using BuildPane.Core.Abstractions;

namespace BuildPane.Cli.Commands;

public sealed class StartupStatusCommand(CommandOutput outputService, IStartupManager startup) : BuildPaneCommand<OutputSettings>(outputService)
{
    protected override async Task<int> RunAsync(OutputSettings settings, CancellationToken cancellationToken)
    {
        var status = await startup.GetStatusAsync(cancellationToken);
        if (settings.Json) Output.Json(status);
        else Output.Line(status.IsEnabled ? $"Startup: {status.Mode} ({(status.IsHealthy ? "healthy" : "unhealthy")}){(status.Detail is null ? "" : " - " + status.Detail)}" : "Startup: disabled.");
        return status.IsEnabled && !status.IsHealthy ? 1 : 0;
    }
}
