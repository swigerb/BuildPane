using System.Globalization;
using System.Text.RegularExpressions;
using BuildPane.Core.Abstractions;
using BuildPane.Core.Models;

namespace BuildPane.Runner.Diagnostics;

public sealed class DiagnosticsParser : IDiagnosticsParser
{
    public RunnerSignal? ParseOutput(string line)
    {
        if (string.IsNullOrWhiteSpace(line)) return null;
        DateTimeOffset? timestamp = Timestamp(line);
        string text = line.Trim();
        if (text.Contains("registration has been deleted from the server", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("no longer exists on the server", StringComparison.OrdinalIgnoreCase)) return new RegistrationLostSignal(timestamp, text);
        if (text.Contains("Runner reconnected", StringComparison.OrdinalIgnoreCase)) return new ReconnectedSignal(timestamp);
        if (text.Contains("Runner connect error", StringComparison.OrdinalIgnoreCase) || text.Contains("Connect error", StringComparison.OrdinalIgnoreCase)) return new ConnectionLostSignal(timestamp, text);
        if (text.Contains("Listening for Jobs", StringComparison.OrdinalIgnoreCase)) return new ListeningSignal(timestamp);
        if (text.Contains("Self-update", StringComparison.OrdinalIgnoreCase) || text.Contains("Self update", StringComparison.OrdinalIgnoreCase) || text.Contains("Runner update in progress", StringComparison.OrdinalIgnoreCase)) return new SelfUpdateSignal(timestamp, text);
        Match job = Regex.Match(text, @"(?:^|: )Running job: (.+)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        if (job.Success) return new JobStartedSignal(timestamp, job.Groups[1].Value.Trim());
        job = Regex.Match(text, @"(?:^|: )Job (.+) completed with result: ([A-Za-z]+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        if (job.Success) return new JobCompletedSignal(timestamp, job.Groups[1].Value.Trim(), Result(job.Groups[2].Value));
        job = Regex.Match(text, @"(?:^| )(?:Runner version|Current runner version|Version):?\s+['""]?v?(\d+\.\d+\.\d+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        if (job.Success) return new RunnerVersionSignal(timestamp, job.Groups[1].Value);
        return null;
    }

    public IWorkerLogParser CreateWorkerLogParser() => new WorkerLogParser();

    internal static DateTimeOffset? Timestamp(string line)
    {
        Match match = Regex.Match(line, @"\d{4}-\d{2}-\d{2}[ T]\d{2}:\d{2}:\d{2}(?:\.\d+)?(?:Z|[+-]\d{2}:\d{2})", RegexOptions.CultureInvariant);
        return match.Success && DateTimeOffset.TryParse(match.Value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out DateTimeOffset timestamp) ? timestamp : null;
    }

    internal static JobResult Result(string value) => value.ToUpperInvariant() switch
    {
        "SUCCEEDED" => JobResult.Succeeded, "SUCCEEDEDWITHISSUES" => JobResult.SucceededWithIssues, "FAILED" => JobResult.Failed,
        "CANCELED" or "CANCELLED" => JobResult.Canceled, "SKIPPED" => JobResult.Skipped, "ABANDONED" => JobResult.Abandoned, _ => JobResult.Unknown,
    };
}
