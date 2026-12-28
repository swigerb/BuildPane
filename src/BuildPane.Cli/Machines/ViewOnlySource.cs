using BuildPane.Core.Abstractions;
using BuildPane.Core.Models;

namespace BuildPane.Cli.Machines;

/// <summary>The daemon of another machine, which can be looked at but not changed from here.</summary>
internal sealed class ViewOnlySource(IDashboardSource source, string machine) : IDashboardSource
{
    public DashboardMode Mode => source.Mode;
    public DashboardSnapshot Current => source.Current;
    public Task<string?> Completion => source.Completion;
    public IAsyncEnumerable<LogEntry> ReadLogsAsync(CancellationToken cancellationToken = default) => source.ReadLogsAsync(cancellationToken);

    public Task<DashboardCommandResult> SendAsync(DashboardCommand command, CancellationToken cancellationToken = default) =>
        command.Kind == DashboardCommandKind.ListProcesses ? source.SendAsync(command, cancellationToken) : Task.FromResult(new DashboardCommandResult(false, Notice(machine)));

    public ValueTask DisposeAsync() => source.DisposeAsync();

    internal static string Notice(string machine) => $"{machine} is view only. Run this on {machine} itself.";
}
