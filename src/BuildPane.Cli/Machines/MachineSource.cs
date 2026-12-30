using BuildPane.Core.Abstractions;
using BuildPane.Core.Models;

namespace BuildPane.Cli.Machines;

/// <summary>The daemon of another machine. Its answers say which machine they are about, and a view-only machine takes no changes.</summary>
internal sealed class MachineSource(IDashboardSource source, MachineProfile machine) : IDashboardSource
{
    public MachineProfile Machine => machine;
    public DashboardMode Mode => source.Mode;
    public DashboardSnapshot Current => source.Current;
    public Task<string?> Completion => source.Completion;
    public IAsyncEnumerable<LogEntry> ReadLogsAsync(CancellationToken cancellationToken = default) => source.ReadLogsAsync(cancellationToken);

    public async Task<DashboardCommandResult> SendAsync(DashboardCommand command, CancellationToken cancellationToken = default)
    {
        // No key asks for this. A machine without a daemon could not be reached again from here.
        if (command.Kind == DashboardCommandKind.Shutdown) return new(false, $"Stop the daemon on {machine.Name} itself.");
        if (machine.ViewOnly && command.Kind != DashboardCommandKind.ListProcesses) return new(false, Notice(machine.Name));
        DashboardCommandResult result = await source.SendAsync(command, cancellationToken);
        if (!result.Accepted && source.Completion.IsCompleted) return new(false, $"The connection to {machine.Name} was lost, so it is not known whether this was done.");
        return result.Message is null ? result : result with { Message = $"{machine.Name}: {result.Message}" };
    }

    public ValueTask DisposeAsync() => source.DisposeAsync();

    internal static string Notice(string machine) => $"{machine} is view only. Run this on {machine} itself, or remove \"viewOnly\" in config.json.";
}
