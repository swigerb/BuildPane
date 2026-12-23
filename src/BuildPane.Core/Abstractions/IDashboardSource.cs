using BuildPane.Core.Models;

namespace BuildPane.Core.Abstractions;

/// <summary>
/// What the dashboard and plain-text mode consume. The in-process fleet and an attached daemon look the same here.
/// </summary>
public interface IDashboardSource : IAsyncDisposable
{
    DashboardMode Mode { get; }

    /// <summary>Latest immutable snapshot. Cheap, so a render loop can poll it.</summary>
    DashboardSnapshot Current { get; }

    /// <summary>Ends when supervision stops or the connection is lost, with a reason to show if there is one.</summary>
    Task<string?> Completion { get; }

    /// <summary>Recent redacted lines, then new ones.</summary>
    IAsyncEnumerable<LogEntry> ReadLogsAsync(CancellationToken cancellationToken = default);

    Task<DashboardCommandResult> SendAsync(DashboardCommand command, CancellationToken cancellationToken = default);
}
