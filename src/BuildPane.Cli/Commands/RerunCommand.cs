using BuildPane.Cli.Composition;

namespace BuildPane.Cli.Commands;

public sealed class RerunCommand(CommandOutput output, RerunService rerun) : BuildPaneCommand<RerunSettings>(output)
{
    protected override async Task<int> RunAsync(RerunSettings settings, CancellationToken cancellationToken)
    {
        await rerun.RerunAsync(settings.RunId, cancellationToken);
        if (settings.Json) Output.Json(new RerunOutput(CommandHelpers.RunId(settings.RunId), "requested"));
        else Output.Line("Requested rerun of failed jobs.");
        return 0;
    }
}
