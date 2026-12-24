using System.Text.RegularExpressions;
using BuildPane.Core.Abstractions;
using BuildPane.Core.Models;

namespace BuildPane.Runner.Diagnostics;

internal sealed class WorkerLogParser : IWorkerLogParser
{
    private int number;
    private string? step;
    private bool skipJobMessage;
    private bool canceled;

    public IReadOnlyList<RunnerSignal> Parse(string line)
    {
        if (string.IsNullOrWhiteSpace(line)) return [];
        DateTimeOffset? time = DiagnosticsParser.Timestamp(line);
        if (line.Contains("Job message:", StringComparison.OrdinalIgnoreCase)) { skipJobMessage = true; return []; }
        if (skipJobMessage)
        {
            Match jobId = Regex.Match(line, @"""jobId""\s*:\s*""([0-9a-fA-F-]{36})""", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            if (jobId.Success && Guid.TryParse(jobId.Groups[1].Value, out Guid value)) return [new WorkerJobIdSignal(time, value)];
            if (Regex.IsMatch(line, @"^\[\d{4}-\d{2}-\d{2} ", RegexOptions.CultureInvariant) && !line.Contains("Job message:", StringComparison.OrdinalIgnoreCase)) skipJobMessage = false;
            else return [];
        }
        Match match = Regex.Match(line, @"Job ID:?\s*([0-9a-fA-F-]{36})|JobId[=: ]+([0-9a-fA-F-]{36})", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        if (match.Success && Guid.TryParse(match.Groups[1].Success ? match.Groups[1].Value : match.Groups[2].Value, out Guid id))
            return [new WorkerJobIdSignal(time, id)];
        match = Regex.Match(line, @"Processing step: DisplayName='(.*)'", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        if (match.Success)
        {
            if (step is not null)
            {
                string old = step;
                return [new StepCompletedSignal(time, number, old, canceled ? StepStatus.Canceled : StepStatus.Unknown), Start(match.Groups[1].Value, time)];
            }
            return [Start(match.Groups[1].Value, time)];
        }
        if (line.Contains("Skipping step due to condition evaluation.", StringComparison.OrdinalIgnoreCase) && step is not null)
        {
            string old = step;
            step = null;
            return [new StepCompletedSignal(time, number, old, StepStatus.Skipped)];
        }
        if (line.Contains("Update job result with current step result 'Failed'", StringComparison.OrdinalIgnoreCase) && step is not null)
        {
            string old = step;
            step = null;
            return [new StepCompletedSignal(time, number, old, StepStatus.Failed)];
        }
        match = Regex.Match(line, @"Step result:\s*(.*)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        if (match.Success && step is not null)
        {
            string old = step;
            step = null;
            string result = match.Groups[1].Value.Trim();
            StepStatus status = result.ToUpperInvariant() switch { "FAILED" => StepStatus.Failed, "CANCELED" or "CANCELLED" => StepStatus.Canceled, "SKIPPED" => StepStatus.Skipped, _ => StepStatus.Succeeded };
            return [new StepCompletedSignal(time, number, old, status)];
        }
        if (line.Contains("Cancellation/Shutdown message received.", StringComparison.OrdinalIgnoreCase))
        {
            canceled = true;
            return [];
        }
        if (line.Contains("Job completed.", StringComparison.OrdinalIgnoreCase))
        {
            bool wasCanceled = canceled;
            canceled = false;
            if (step is null) return [];
            string old = step;
            step = null;
            return [new StepCompletedSignal(time, number, old, wasCanceled ? StepStatus.Canceled : StepStatus.Unknown)];
        }
        match = Regex.Match(line, @"(?:Job result|Job completed with result):\s*(\w+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        if (match.Success) return [new WorkerJobResultSignal(time, DiagnosticsParser.Result(match.Groups[1].Value))];
        return [];
    }

    private StepStartedSignal Start(string name, DateTimeOffset? time)
    {
        step = name;
        return new(time, ++number, name);
    }
}
