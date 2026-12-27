using BuildPane.Cli.Composition;
using BuildPane.Core.Abstractions;
using BuildPane.Core.Models;

namespace BuildPane.Cli.Commands;

public sealed class RunnerListCommand(CommandOutput outputService, IConfigStore config) : BuildPaneCommand<OutputSettings>(outputService)
{
    protected override async Task<int> RunAsync(OutputSettings settings, CancellationToken cancellationToken)
    {
        var configuration = await config.LoadAsync(cancellationToken);
        if (settings.Json) Output.Json<IReadOnlyList<RunnerProfile>>(configuration.Runners);
        else if (configuration.Runners.Count == 0) Output.Line("No runners configured. Run 'buildpane init' to add one.");
        else Output.Table(["ID", "Name", "Scope", "Target", "Mode"], configuration.Runners.Select(runner => new string?[] {
            runner.Id, runner.Name, runner.Scope.ToString(), runner.Target, runner.Removing is not null ? "Removing" : runner.Ephemeral ? "Ephemeral" : "Persistent" }));
        return 0;
    }
}
