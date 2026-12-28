using BuildPane.Cli.Composition;
using BuildPane.Core.Abstractions;
using BuildPane.Core.Models;

namespace BuildPane.Cli.Commands;

public sealed class HistoryCommand(CommandOutput outputService, IRunHistoryStore history) : BuildPaneCommand<HistoryRunSettings>(outputService)
{
    protected override async Task<int> RunAsync(HistoryRunSettings settings, CancellationToken cancellationToken)
    {
        if (settings.RunId is not null) return await RunDetailsAsync(settings, CommandHelpers.RunId(settings.RunId), cancellationToken);
        var jobs = await history.QueryAsync(Query(settings, 50), cancellationToken);
        if (settings.Json) Output.HistoryJson(jobs);
        else if (jobs.Count == 0) Output.Line("No runs found.");
        else Output.Table(["Started", "Runner", "Repository", "Job", "Result", "Duration"], jobs.Select(job =>
            new string?[] { job.StartedAt.ToString("u"), job.RunnerId, job.Repository, job.JobName, job.Result.ToString(),
                job.CompletedAt is null ? null : CommandHelpers.Duration(job.ElapsedAt(job.CompletedAt.Value)) }));
        return 0;
    }

    private async Task<int> RunDetailsAsync(HistoryRunSettings settings, long run, CancellationToken cancellationToken)
    {
        var jobs = await history.QueryAsync(Query(settings, int.MaxValue) with { RunId = run, IncludeSteps = true }, cancellationToken);
        if (settings.Json) { Output.HistoryJson(jobs, steps: true); return 0; }
        if (jobs.Count == 0) Output.Line("No matching runs found.");
        foreach (JobExecution job in jobs)
        {
            string duration = job.CompletedAt is { } completed ? $" | Duration: {CommandHelpers.Duration(job.ElapsedAt(completed))}" : "";
            Output.Line($"Job: {job.JobName} | Runner: {job.RunnerId} | Started: {job.StartedAt:u} | Result: {job.Result}{duration}");
            if (job.Steps.Count == 0) Output.Line("Steps were not recorded for this job.");
            else Output.Table(["#", "Step", "Result", "Duration", "Average", ""], job.Steps.Select(step => new string?[]
            {
                step.Number.ToString(System.Globalization.CultureInfo.InvariantCulture), step.Name, step.Status.ToString(),
                step.CompletedAt is { } end && step.Status != StepStatus.Skipped ? CommandHelpers.Duration(end - step.StartedAt) : null,
                step.Average is { } average ? CommandHelpers.Duration(average) : null, step.Slower == true ? "Slower than usual" : null,
            }));
        }
        return 0;
    }

    internal static RunHistoryQuery Query(HistorySettings settings, int defaultLimit)
    {
        if (settings.Limit is < 1) throw new BuildPaneException("--limit must be positive.") { Code = ErrorCodes.InvalidArgument };
        DateTimeOffset? since = settings.Since is null ? null : DateTimeOffset.TryParse(settings.Since, out var date) ? date
            : throw new BuildPaneException("--since must be a date.") { Code = ErrorCodes.InvalidArgument };
        return new() { Limit = settings.Limit ?? defaultLimit, Repository = settings.Repository, RunnerId = settings.Runner,
            Result = settings.Result is null ? null : CommandHelpers.Parse<JobResult>(settings.Result, JobResult.Unknown), Since = since };
    }
}
