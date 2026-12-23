using BuildPane.Core.Models;

namespace BuildPane.Core.Abstractions;

public interface IDiagnosticsParser
{
    /// <summary>Returns null for lines without meaning to BuildPane. Never throws on unexpected text.</summary>
    RunnerSignal? ParseOutput(string line);

    /// <summary>Creates a parser for one worker log; it remembers the current step between lines.</summary>
    IWorkerLogParser CreateWorkerLogParser();
}

/// <summary>Not thread-safe.</summary>
public interface IWorkerLogParser
{
    IReadOnlyList<RunnerSignal> Parse(string line);
}

public interface IDiagnosticsTailer
{
    /// <summary>
    /// Follows the first worker log created at or after <paramref name="jobStartedAt"/>, and the matching job log, until
    /// canceled. Allows for clock rounding and for files that roll over or disappear. Reads nothing outside
    /// <c>_diag</c>.
    /// </summary>
    IAsyncEnumerable<RunnerSignal> TailAsync(
        string runnerDirectory,
        DateTimeOffset jobStartedAt,
        CancellationToken cancellationToken = default);
}
