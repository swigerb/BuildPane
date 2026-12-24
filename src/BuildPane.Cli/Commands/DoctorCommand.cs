using BuildPane.Cli.Composition;
using BuildPane.Cli.Doctor;

namespace BuildPane.Cli.Commands;

public sealed class DoctorCommand(CommandOutput outputService, DoctorRunner doctor) : BuildPaneCommand<OutputSettings>(outputService)
{
    protected override async Task<int> RunAsync(OutputSettings settings, CancellationToken cancellationToken)
    {
        var results = await doctor.RunAsync(cancellationToken);
        if (settings.Json) Output.Json<IReadOnlyList<DoctorResult>>(results);
        else Output.Table(["Check", "Status", "Details"], results.Select(result => new string?[] { result.Name, result.Severity.ToString(), result.Message }));
        return results.Any(result => result.Severity == DoctorSeverity.Failed) ? 1 : 0;
    }
}
