using System.Globalization;
using BuildPane.Cli.Composition;
using BuildPane.Core.Abstractions;
using BuildPane.Core.Models;

namespace BuildPane.Cli.Commands;

public sealed class LogsCommand(CommandOutput output, IRunHistoryStore history, IAppPaths paths) : BuildPaneCommand<LogsSettings>(output)
{
    protected override async Task<int> RunAsync(LogsSettings settings, CancellationToken cancellationToken)
    {
        if (settings.LastFailed && settings.RunId is not null) throw new BuildPaneException("Specify either a run ID or --last-failed, not both.") { Code = ErrorCodes.InvalidArgument };
        if (!settings.LastFailed && settings.RunId is null) throw new BuildPaneException("Specify a run ID or --last-failed.") { Code = ErrorCodes.InvalidArgument };
        long? run = null;
        if (settings.RunId is not null)
        {
            run = CommandHelpers.RunId(settings.RunId);
        }
        var jobs = await history.QueryAsync(settings.LastFailed
            ? new() { Result = JobResult.Failed, Limit = 1, IncludeExcerpt = true }
            : new() { RunId = run, Limit = int.MaxValue, IncludeExcerpt = true }, cancellationToken);
        if (settings.Json) Output.HistoryJson(jobs);
        else if (jobs.Count == 0) Output.Line("No matching runs found.");
        else
        {
            foreach (JobExecution job in jobs)
            {
                Output.Line($"Run: {job.RunId?.ToString(CultureInfo.InvariantCulture) ?? "unknown"} | Job: {job.JobName} | Result: {job.Result}");
                if (job.RunUrl is not null) Output.Line("URL: " + job.RunUrl);
                if (job.FailingStep is not null) Output.Line("Failing step: " + job.FailingStep);
                if (job.LogExcerpt is not null)
                    foreach (string line in job.LogExcerpt.ReplaceLineEndings("\n").Split('\n')) Output.Line(line);
            }
        }
        if (!settings.Json) Output.Line($"Log files: {paths.LogsDirectory} (daemon.log: BuildPane's messages, jobs.log: the latest job output)");
        return 0;
    }
}
