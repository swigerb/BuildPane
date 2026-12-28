using BuildPane.Cli.Composition;
using BuildPane.Cli.Doctor;
using BuildPane.Core.Abstractions;

namespace BuildPane.Cli.Commands;

public sealed class DoctorCommand(CommandOutput outputService, DoctorRunner doctor, IDesktopNotifications? notifications = null) : BuildPaneCommand<DoctorSettings>(outputService)
{
    protected override async Task<int> RunAsync(DoctorSettings settings, CancellationToken cancellationToken)
    {
        var results = await doctor.RunAsync(cancellationToken);
        if (settings.TestNotification && notifications is not null)
        {
            string? problem = await notifications.SendAsync("Test notification", "BuildPane can notify you about jobs.", cancellationToken);
            results = [.. results, problem is null ? new("Test notification", DoctorSeverity.Passed, "Sent. If it didn't appear, check the notification settings of the system.")
                : new("Test notification", DoctorSeverity.Failed, problem)];
        }
        if (settings.Json) Output.Json<IReadOnlyList<DoctorResult>>(results);
        else Output.Table(["Check", "Status", "Details"], results.Select(result => new string?[] { result.Name, result.Severity.ToString(), result.Message }));
        return results.Any(result => result.Severity == DoctorSeverity.Failed) ? 1 : 0;
    }
}
