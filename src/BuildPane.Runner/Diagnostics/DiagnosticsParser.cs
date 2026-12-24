using System.Globalization;
using System.Text.RegularExpressions;
using BuildPane.Core.Abstractions;
using BuildPane.Core.Models;

namespace BuildPane.Runner.Diagnostics;

public sealed class DiagnosticsParser : IDiagnosticsParser
{
    private static readonly Regex PageTimestamp = new(
        @"^(?<time>\d{4}-\d{2}-\d{2}[ T]\d{2}:\d{2}:\d{2}(?:\.\d+)?(?:Z|[+-]\d{2}:\d{2}))(?:\s+|$)",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    public RunnerSignal? ParseOutput(string line)
    {
        if (string.IsNullOrWhiteSpace(line)) return null;
        DateTimeOffset? timestamp = Timestamp(line);
        string text = line.Trim();
        string message = Regex.Replace(text, @"^\d{4}-\d{2}-\d{2}[ T]\d{2}:\d{2}:\d{2}(?:\.\d+)?(?:Z|[+-]\d{2}:\d{2})\s*:\s*", "", RegexOptions.CultureInvariant);
        Match job = Regex.Match(message, @"^Running job: (.+)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        if (job.Success) return new JobStartedSignal(timestamp, job.Groups[1].Value.Trim());
        job = Regex.Match(message, @"^Job (.+) completed with result: ([A-Za-z]+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        if (job.Success) return new JobCompletedSignal(timestamp, job.Groups[1].Value.Trim(), Result(job.Groups[2].Value));
        if (message.StartsWith("registration has been deleted from the server", StringComparison.OrdinalIgnoreCase) ||
            message.StartsWith("The runner no longer exists on the server", StringComparison.OrdinalIgnoreCase) ||
            message.StartsWith("Runner no longer exists on the server", StringComparison.OrdinalIgnoreCase) ||
            message.StartsWith("no longer exists on the server", StringComparison.OrdinalIgnoreCase) ||
            message.StartsWith("The registration has been deleted from the server", StringComparison.OrdinalIgnoreCase) ||
            message.StartsWith("Failed to create a session. The runner registration has been deleted from the server", StringComparison.OrdinalIgnoreCase) ||
            message.StartsWith("Runner registration has been deleted from the server", StringComparison.OrdinalIgnoreCase)) return new RegistrationLostSignal(timestamp, text);
        if (message.StartsWith("Runner reconnected", StringComparison.OrdinalIgnoreCase)) return new ReconnectedSignal(timestamp);
        if (message.StartsWith("Runner connect error", StringComparison.OrdinalIgnoreCase) || message.StartsWith("Connect error", StringComparison.OrdinalIgnoreCase)) return new ConnectionLostSignal(timestamp, text);
        if (message.StartsWith("Listening for Jobs", StringComparison.OrdinalIgnoreCase)) return new ListeningSignal(timestamp);
        if (message.StartsWith("Self-update", StringComparison.OrdinalIgnoreCase) || message.StartsWith("Self update", StringComparison.OrdinalIgnoreCase) ||
            message.StartsWith("Runner update in progress", StringComparison.OrdinalIgnoreCase)) return new SelfUpdateSignal(timestamp, text);
        job = Regex.Match(message, @"^(?:Runner version|Current runner version|Version):?\s+['""]?v?(\d+\.\d+\.\d+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        if (job.Success) return new RunnerVersionSignal(timestamp, job.Groups[1].Value);
        return null;
    }

    public IWorkerLogParser CreateWorkerLogParser() => new WorkerLogParser();

    internal static DateTimeOffset? Timestamp(string line)
    {
        Match match = Regex.Match(line, @"\d{4}-\d{2}-\d{2}[ T]\d{2}:\d{2}:\d{2}(?:\.\d+)?(?:Z|[+-]\d{2}:\d{2})", RegexOptions.CultureInvariant);
        return match.Success && DateTimeOffset.TryParse(match.Value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out DateTimeOffset timestamp) ? timestamp : null;
    }

    internal static (DateTimeOffset? Timestamp, string Text) StepOutput(string line)
    {
        if (line.StartsWith('\uFEFF')) line = line[1..];
        Match match = PageTimestamp.Match(line);
        if (match.Success && DateTimeOffset.TryParse(match.Groups["time"].Value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out DateTimeOffset timestamp))
            return (timestamp, line[match.Length..]);
        return (null, line);
    }

    internal static JobResult Result(string value) => value.ToUpperInvariant() switch
    {
        "SUCCEEDED" => JobResult.Succeeded, "SUCCEEDEDWITHISSUES" => JobResult.SucceededWithIssues, "FAILED" => JobResult.Failed,
        "CANCELED" or "CANCELLED" => JobResult.Canceled, "SKIPPED" => JobResult.Skipped, "ABANDONED" => JobResult.Abandoned, _ => JobResult.Unknown,
    };
}
