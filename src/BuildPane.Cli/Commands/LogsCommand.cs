using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using BuildPane.Cli.Composition;
using BuildPane.Core.Abstractions;
using BuildPane.Core.Models;

namespace BuildPane.Cli.Commands;

public sealed class LogsCommand(CommandOutput output, IRunHistoryStore history, IAppPaths paths, IJobLogStore jobLogs) : BuildPaneCommand<LogsSettings>(output)
{
    protected override async Task<int> RunAsync(LogsSettings settings, CancellationToken cancellationToken)
    {
        if (settings.LastFailed && settings.RunId is not null) throw new BuildPaneException("Specify either a run ID or --last-failed, not both.") { Code = ErrorCodes.InvalidArgument };
        if (!settings.LastFailed && settings.RunId is null) throw new BuildPaneException("Specify a run ID or --last-failed.") { Code = ErrorCodes.InvalidArgument };
        if (settings.Search is { Length: 0 }) throw new BuildPaneException("--search needs a text.") { Code = ErrorCodes.InvalidArgument };
        bool full = settings.Full || settings.Search is not null;
        long? run = null;
        if (settings.RunId is not null)
        {
            run = CommandHelpers.RunId(settings.RunId);
        }
        var jobs = await history.QueryAsync(settings.LastFailed
            ? new() { Result = JobResult.Failed, Limit = 1, IncludeExcerpt = true }
            : new() { RunId = run, Limit = int.MaxValue, IncludeExcerpt = true }, cancellationToken);
        if (settings.Json && full)
        {
            JsonArray json = JsonOutput.History(jobs);
            for (int index = 0; index < jobs.Count; index++)
                json[index]!["log"] = await LinesAsync(jobs[index]) is { } lines ? new JsonArray([.. lines.Select(line => JsonSerializer.SerializeToNode(line, CliJsonContext.Default.JobLogLine))]) : null;
            Output.Json(json);
        }
        else if (settings.Json) Output.HistoryJson(jobs);
        else if (jobs.Count == 0) Output.Line("No matching runs found.");
        else
        {
            foreach (JobExecution job in jobs)
            {
                Output.Line($"Run: {job.RunId?.ToString(CultureInfo.InvariantCulture) ?? "unknown"} | Job: {job.JobName} | Result: {job.Result}");
                if (job.RunUrl is not null) Output.Line("URL: " + job.RunUrl);
                if (job.FailingStep is not null) Output.Line("Failing step: " + job.FailingStep);
                if (full)
                {
                    IReadOnlyList<JobLogLine>? lines = await LinesAsync(job);
                    if (lines is null) Output.Line("No full log was kept for this job.");
                    else if (lines.Count == 0) Output.Line(settings.Search is null ? "The log is empty." : "No line contains this text.");
                    else foreach (JobLogLine line in lines) Output.Raw((settings.Search is null ? "" : line.Number.ToString(CultureInfo.InvariantCulture) + ": ") + Text(line));
                }
                else if (job.LogExcerpt is not null)
                    foreach (string line in job.LogExcerpt.ReplaceLineEndings("\n").Split('\n')) Output.Line(line);
            }
        }
        if (!settings.Json) Output.Line($"Log files: {paths.LogsDirectory} (daemon.log: BuildPane's messages, jobs.log: the latest job output, jobs: full logs)");
        return 0;

        async Task<IReadOnlyList<JobLogLine>?> LinesAsync(JobExecution job)
        {
            IReadOnlyList<JobLogLine>? lines = await jobLogs.ReadAsync(job, cancellationToken);
            return settings.Search is { } text ? lines?.Where(line => line.Matches(text)).ToArray() : lines;
        }
    }

    private static string Text(JobLogLine line) => (line.Time is { } time ? time.ToLocalTime().ToString("HH:mm:ss ", CultureInfo.InvariantCulture) : "") + line.Text;
}
