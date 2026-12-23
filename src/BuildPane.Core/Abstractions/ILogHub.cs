using BuildPane.Core.Models;

namespace BuildPane.Core.Abstractions;

/// <summary>
/// The only way log text enters BuildPane. It redacts, strips control characters, stamps, numbers and buffers each
/// line before anyone can read it.
/// </summary>
public interface ILogHub
{
    /// <summary>Never blocks and never throws because of slow subscribers.</summary>
    /// <param name="timestamp">Null uses the current time.</param>
    void Publish(string? runnerId, LogSource source, LogSeverity severity, string text, DateTimeOffset? timestamp = null);

    /// <summary>
    /// Yields buffered entries, then new ones. A subscriber that falls behind loses its oldest unread entries, which
    /// shows as a gap in <see cref="LogEntry.Sequence"/>.
    /// </summary>
    IAsyncEnumerable<LogEntry> SubscribeAsync(CancellationToken cancellationToken = default);
}
