using System.Globalization;
using BuildPane.Core.Models;

namespace BuildPane.Core.Abstractions;

/// <summary>The masked output of finished jobs, one file for each job. See <see cref="JobLogSettings"/> for how long it is kept.</summary>
public interface IJobLogStore
{
    /// <summary>Starts the log of a job. Null when logs are turned off or cannot be written, which is reported and does not affect the job.</summary>
    Task<IJobLogWriter?> CreateAsync(JobExecution job, CancellationToken cancellationToken = default);

    /// <summary>Null when no log was kept, or not anymore.</summary>
    Task<IReadOnlyList<JobLogLine>?> ReadAsync(JobExecution job, CancellationToken cancellationToken = default);

    /// <summary>Removes the logs that are too old, and then the oldest ones until the rest fits in the size limit.</summary>
    Task PruneAsync(CancellationToken cancellationToken = default);
}

/// <summary>Not thread-safe. Disposing it finishes the log.</summary>
public interface IJobLogWriter : IDisposable
{
    /// <param name="line">Already masked, without line breaks. It can be read as soon as this returns.</param>
    void Write(DateTimeOffset time, string line);
}

/// <param name="Number">1-based.</param>
/// <param name="Time">Null for a note by BuildPane.</param>
public sealed record JobLogLine(int Number, DateTimeOffset? Time, string Text)
{
    public bool Matches(string text) => Text.Contains(text, StringComparison.OrdinalIgnoreCase);

    /// <summary>GitHub's runner puts this in front of what made a step fail.</summary>
    public bool IsError => Text.Contains("##[error]", StringComparison.OrdinalIgnoreCase);

    internal const string TimeFormat = "yyyy-MM-dd'T'HH:mm:ss.fff'Z'";

    internal static JobLogLine Parse(int number, string line)
    {
        int length = "2026-01-01T00:00:00.000Z".Length;
        return line.Length > length && line[length] == ' ' && DateTimeOffset.TryParseExact(line.AsSpan(0, length), TimeFormat, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out DateTimeOffset time)
            ? new(number, time, line[(length + 1)..]) : new(number, null, line);
    }
}
