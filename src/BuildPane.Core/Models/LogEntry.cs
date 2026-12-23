namespace BuildPane.Core.Models;

public enum LogSource
{
    BuildPane,
    Stdout,
    Stderr,
    Step,
}

public enum LogSeverity
{
    Info,
    Notice,
    Warning,
    Error,
}

/// <summary>A redacted log line. Only <c>ILogHub</c> creates these from raw text.</summary>
/// <param name="Sequence">Increases by one per entry within a supervising process, so gaps reveal dropped lines.</param>
/// <param name="RunnerId">Null for messages about BuildPane itself.</param>
public sealed record LogEntry(
    long Sequence,
    DateTimeOffset Timestamp,
    string? RunnerId,
    LogSource Source,
    LogSeverity Severity,
    string Text);
