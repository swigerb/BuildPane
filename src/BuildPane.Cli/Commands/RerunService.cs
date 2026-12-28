using System.Globalization;
using BuildPane.Core.Abstractions;
using BuildPane.Core.Models;

namespace BuildPane.Cli.Commands;

public sealed class RerunService(IRunHistoryStore history, IConfigStore config, IGitHubClient github, IProcessRunner processes, ISecretRedactor redactor)
{
    public async Task RerunAsync(string? runId, CancellationToken cancellationToken = default)
    {
        if (!long.TryParse(runId, NumberStyles.None, CultureInfo.InvariantCulture, out long run) || run <= 0)
            throw new BuildPaneException("Run ID must be a positive GitHub workflow run ID.") { Code = ErrorCodes.InvalidArgument };
        await RerunAsync(run, cancellationToken);
    }

    public async Task RerunAsync(long run, CancellationToken cancellationToken = default)
    {
        if (run <= 0) throw new BuildPaneException("Run ID must be a positive GitHub workflow run ID.") { Code = ErrorCodes.InvalidArgument };
        var jobs = await history.QueryAsync(new() { RunId = run, Limit = int.MaxValue }, cancellationToken);
        if (jobs.Count == 0) throw new BuildPaneException("No matching runs found.") { Code = ErrorCodes.NotFound };
        string[] repositories = jobs.Select(job => job.Repository).Where(repository => repository is not null).Distinct(StringComparer.OrdinalIgnoreCase).Cast<string>().ToArray();
        if (repositories.Length != 1) throw new BuildPaneException(repositories.Length == 0 ? "The repository is unavailable for this run." : "This run ID matches multiple repositories; use gh directly to choose one.");
        string repository = repositories[0];
        string[] parts = repository.Split('/');
        if (parts.Length != 2 || parts.Any(part => string.IsNullOrWhiteSpace(part) || part is "." or ".." || part.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not '_' and not '-' and not '.')))
            throw new BuildPaneException("The repository is invalid for this run.");
        BuildPaneConfig configuration = await config.LoadAsync(cancellationToken);
        string? gitHubUrl = jobs.Select(job => configuration.Runners.FirstOrDefault(runner => runner.Id == job.RunnerId)?.GitHubUrl).FirstOrDefault(url => url is not null);
        gitHubUrl ??= "https://github.com";
        GitHubCliStatus status = await github.GetCliStatusAsync(gitHubUrl, cancellationToken);
        if (status != GitHubCliStatus.Authenticated) throw new BuildPaneException(status == GitHubCliStatus.NotInstalled ? "GitHub CLI (gh) is not installed." : "GitHub CLI (gh) is not authenticated; run gh auth login.") { Code = ErrorCodes.GitHub };
        string host = new Uri(gitHubUrl).Host;
        string target = host.Equals("github.com", StringComparison.OrdinalIgnoreCase) ? repository : host + "/" + repository;
        ProcessResult result;
        try { result = await processes.RunAsync(new("gh", ["run", "rerun", run.ToString(CultureInfo.InvariantCulture), "--failed", "--repo", target]), TimeSpan.FromSeconds(30), cancellationToken); }
        catch (System.ComponentModel.Win32Exception) { throw new BuildPaneException("GitHub CLI (gh) is not installed.") { Code = ErrorCodes.GitHub }; }
        if (result.ExitCode != 0) throw new BuildPaneException("GitHub CLI could not rerun failed jobs: " + redactor.Redact(result.StandardError.Trim())) { Code = ErrorCodes.GitHub };
    }
}
