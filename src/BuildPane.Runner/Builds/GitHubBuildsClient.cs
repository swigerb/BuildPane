using System.Collections.Concurrent;
using System.ComponentModel;
using System.Globalization;
using System.Text.Json;
using BuildPane.Core.Abstractions;
using BuildPane.Core.Models;
using BuildPane.Core.Redaction;
using BuildPane.Runner.Diagnostics;
using BuildPane.Runner.Supervision;

namespace BuildPane.Runner.Builds;

/// <summary>
/// Uses <c>gh api --include</c>, because the headers carry the rate limit and the ETag. An unchanged answer (304) does
/// not count against the rate limit.
/// </summary>
public sealed partial class GitHubBuildsClient(IProcessRunner processes, ISecretRedactor redactor, TimeProvider time) : IBuildsClient, IWorkflowsClient
{
    private const int JobsPerPage = 100;
    private const int MaxJobPages = 3;
    /// <summary>Every status of an unfinished run. GitHub filters by one at a time.</summary>
    internal static readonly string[] ActiveStatuses = ["requested", "pending", "waiting", "queued", "in_progress"];
    private const int MaxCachedAnswers = 200;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);
    /// <summary>A log can have many megabytes.</summary>
    private static readonly TimeSpan LogTimeout = TimeSpan.FromMinutes(3);
    private const int MaxLogLine = 64 * 1024;

    private readonly ConcurrentDictionary<string, (string ETag, string Body)> cache = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, GitHubRateLimit> limits = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, DateTimeOffset> pauses = new(StringComparer.Ordinal);

    public GitHubRateLimit? RateLimit(string host) => limits.GetValueOrDefault(host);
    public DateTimeOffset? RetryAt(string host) => pauses.TryGetValue(host, out DateTimeOffset retry) ? retry : null;

    public async Task<IReadOnlyList<WorkflowRun>> GetRunsAsync(GitHubRepository repository, CancellationToken cancellationToken = default)
    {
        string body = await GetAsync(repository, $"actions/runs?per_page={IBuildsClient.NewestRuns}", cancellationToken);
        return Parse(repository, body, "workflow_runs", item => Run(repository, item));
    }

    public async Task<IReadOnlyList<WorkflowRun>> GetActiveRunsAsync(GitHubRepository repository, CancellationToken cancellationToken = default)
    {
        var runs = new Dictionary<long, WorkflowRun>();
        foreach (string status in ActiveStatuses)
        {
            string body = await GetAsync(repository, $"actions/runs?status={status}&per_page=100", cancellationToken);
            foreach (WorkflowRun run in Parse(repository, body, "workflow_runs", item => Run(repository, item))) runs[run.Id] = run;
        }
        return runs.Values.Where(run => run.IsActive).ToArray();
    }

    public async Task<WorkflowRun> GetRunAsync(GitHubRepository repository, long runId, CancellationToken cancellationToken = default)
    {
        string body = await GetAsync(repository, FormattableString.Invariant($"actions/runs/{runId}"), cancellationToken);
        return Read(repository, body, root => Run(repository, root));
    }

    public async Task<IReadOnlyList<WorkflowJob>> GetJobsAsync(GitHubRepository repository, long runId, CancellationToken cancellationToken = default)
    {
        List<WorkflowJob> jobs = [];
        for (int page = 1; page <= MaxJobPages; page++)
        {
            string path = FormattableString.Invariant($"actions/runs/{runId}/jobs?per_page={JobsPerPage}&page={page}");
            List<WorkflowJob> found = Parse(repository, await GetAsync(repository, path, cancellationToken), "jobs", item => Job(repository, runId, item));
            jobs.AddRange(found);
            if (found.Count < JobsPerPage) break;
        }
        return jobs;
    }

    public async Task<IReadOnlyList<JobLogLine>?> GetJobLogAsync(GitHubRepository repository, long jobId, CancellationToken cancellationToken = default)
    {
        Answer answer;
        // GitHub redirects to a file. It answers 410 for a log that was deleted, and the file is missing (404) for a job that never had one.
        try { answer = await SendAsync(repository, FormattableString.Invariant($"actions/jobs/{jobId}/logs"), [], cancellationToken, LogTimeout); }
        catch (BuildsException error) when (error.Status is 404 or 410) { return null; }
        var key = new PrivateKeyLines();
        List<JobLogLine> lines = [];
        foreach (ReadOnlySpan<char> raw in answer.Body.AsSpan().TrimEnd("\r\n").EnumerateLines())
        {
            var (at, text) = DiagnosticsParser.StepOutput(raw.ToString());
            text = redactor.Redact(key.Mask(JobLogCapture.Clean(text)));
            if (text.Length > MaxLogLine) text = text[..(char.IsHighSurrogate(text[MaxLogLine - 1]) ? MaxLogLine - 1 : MaxLogLine)] + "...";
            // Lines without a time belong to the one before.
            lines.Add(new(lines.Count + 1, at ?? (lines.Count > 0 ? lines[^1].Time : null), text));
        }
        return lines is [{ Text: "" }] ? [] : lines;
    }

    public Task RerunFailedJobsAsync(GitHubRepository repository, long runId, CancellationToken cancellationToken = default) =>
        SendAsync(repository, FormattableString.Invariant($"actions/runs/{runId}/rerun-failed-jobs"), ["-X", "POST"], cancellationToken);

    public Task CancelRunAsync(GitHubRepository repository, long runId, CancellationToken cancellationToken = default) =>
        SendAsync(repository, FormattableString.Invariant($"actions/runs/{runId}/cancel"), ["-X", "POST"], cancellationToken);

    private async Task<string> GetAsync(GitHubRepository repository, string path, CancellationToken cancellationToken, params string[] options)
    {
        string key = $"{repository.Host}/{repository.Name.ToLowerInvariant()}/{path}";
        bool cached = cache.TryGetValue(key, out (string ETag, string Body) known);
        Answer answer = await SendAsync(repository, path, cached ? [.. options, "-H", "If-None-Match: " + known.ETag] : options, cancellationToken);
        if (answer.Status == 304 && cached) return known.Body;
        if (answer.Headers.TryGetValue("etag", out string? etag))
        {
            if (cache.Count >= MaxCachedAnswers) cache.Clear();
            cache[key] = (etag, answer.Body);
        }
        return answer.Body;
    }

    private async Task<Answer> SendAsync(GitHubRepository repository, string path, string[] options, CancellationToken cancellationToken, TimeSpan? timeout = null, string? input = null)
    {
        ProcessResult result;
        Answer? answer = null;
        try
        {
            result = await processes.RunAsync(new("gh", ["api", "--include", "--hostname", repository.Host, .. options, $"repos/{repository.Name}{(path.Length == 0 ? "" : "/")}{path}"]) { StandardInput = input }, timeout ?? Timeout, cancellationToken);
        }
        catch (Win32Exception) { throw Error(BuildsErrorKind.NotInstalled, "GitHub CLI (gh) is not installed; get it from https://cli.github.com."); }
        catch (TimeoutException) { throw Error(BuildsErrorKind.Unreachable, "GitHub did not answer in time."); }

        answer = Answer.Parse(result.StandardOutput);
        RememberLimit(repository.Host, answer);
        if (answer.Status is >= 200 and < 300 or 304) return answer;

        DateTimeOffset now = time.GetUtcNow();
        string detail = redactor.Redact(Message(answer.Body) ?? FirstLine(result.StandardError));
        // gh exits with 4 when it has no credentials for the host.
        if (answer.Status == 401 || answer.Status == 0 && result.ExitCode == 4)
            throw Error(BuildsErrorKind.NotAuthenticated, $"GitHub CLI (gh) is not signed in to {repository.Host}; run gh auth login --hostname {repository.Host}.");
        bool limited = answer.Status == 429 || answer.Status == 403 &&
            (answer.Headers.ContainsKey("retry-after") || detail.Contains("rate limit", StringComparison.OrdinalIgnoreCase));
        if (limited)
        {
            DateTimeOffset retry = answer.Headers.TryGetValue("retry-after", out string? after) && Number(after) is { } seconds ? now.AddSeconds(Math.Clamp(seconds, 1, 3600))
                : RateLimit(repository.Host) is { Remaining: 0 } limit && limit.ResetsAt > now ? limit.ResetsAt : now.AddMinutes(1);
            pauses[repository.Host] = retry;
            throw Error(BuildsErrorKind.RateLimited, "GitHub's request limit is used up.", retry);
        }
        if (answer.Status is 403 or 404)
            throw Error(BuildsErrorKind.NoAccess, $"The account signed in to gh cannot do this in {repository}" + (detail.Length == 0 ? "." : $": {detail}"));
        if (answer.Status is 0 or >= 500)
            throw Error(BuildsErrorKind.Unreachable, "Could not reach GitHub" + (detail.Length == 0 ? "." : $": {detail}"));
        throw Error(BuildsErrorKind.Other, detail.Length == 0 ? $"GitHub answered with HTTP {answer.Status}." : detail);

        BuildsException Error(BuildsErrorKind kind, string message, DateTimeOffset? retry = null) => new(new(kind, message, repository, retry)) { Status = answer?.Status };
    }

    private void RememberLimit(string host, Answer answer)
    {
        if (answer.Headers.TryGetValue("x-ratelimit-limit", out string? limit) && answer.Headers.TryGetValue("x-ratelimit-remaining", out string? remaining) &&
            answer.Headers.TryGetValue("x-ratelimit-reset", out string? reset) && Number(limit) is { } total && Number(remaining) is { } left &&
            long.TryParse(reset, NumberStyles.None, CultureInfo.InvariantCulture, out long seconds) && seconds is > 0 and < 253_402_300_800)
            limits[host] = new(total, left, DateTimeOffset.FromUnixTimeSeconds(seconds));
    }

    private static List<T> Parse<T>(GitHubRepository repository, string body, string name, Func<JsonElement, T> map) =>
        Read(repository, body, root => root.GetProperty(name).EnumerateArray().Select(map).ToList());

    private static T Read<T>(GitHubRepository repository, string body, Func<JsonElement, T> map)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(body);
            return map(document.RootElement);
        }
        catch (Exception error) when (error is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            throw new BuildsException(new(BuildsErrorKind.Other, "GitHub returned an unexpected answer.", repository));
        }
    }

    private static WorkflowRun Run(GitHubRepository repository, JsonElement item)
    {
        BuildState state = State(Text(item, "status"), Text(item, "conclusion"));
        var run = new WorkflowRun
        {
            Id = item.GetProperty("id").GetInt64(), Repository = repository, State = state, CreatedAt = item.GetProperty("created_at").GetDateTimeOffset(),
            Workflow = Text(item, "name") ?? "", Title = Text(item, "display_title") ?? "", Branch = Text(item, "head_branch"), Event = Text(item, "event"),
            Actor = item.TryGetProperty("actor", out JsonElement actor) && actor.ValueKind == JsonValueKind.Object ? Text(actor, "login") : null,
            RunNumber = Integer(item, "run_number") ?? 0, Attempt = (int)(Integer(item, "run_attempt") ?? 1), StartedAt = Date(item, "run_started_at"),
        };
        // GitHub has no completion time for runs; the last update is the closest it reports.
        return run.IsActive ? run : run with { CompletedAt = Date(item, "updated_at") };
    }

    private static WorkflowJob Job(GitHubRepository repository, long runId, JsonElement item)
    {
        string? runner = Text(item, "runner_name");
        string? group = Text(item, "runner_group_name");
        string[] labels = item.TryGetProperty("labels", out JsonElement list) && list.ValueKind == JsonValueKind.Array
            ? list.EnumerateArray().Select(label => label.GetString() ?? "").Where(label => label.Length > 0).ToArray() : [];
        BuildRunnerKind kind = string.IsNullOrEmpty(runner) ? BuildRunnerKind.None
            : labels.Contains("self-hosted", StringComparer.OrdinalIgnoreCase) || group != "GitHub Actions" && !runner.StartsWith("GitHub Actions ", StringComparison.Ordinal)
                ? BuildRunnerKind.OtherSelfHosted : BuildRunnerKind.GitHubHosted;
        return new()
        {
            Id = item.GetProperty("id").GetInt64(), RunId = runId, Repository = repository, Name = Text(item, "name") ?? "", Labels = labels,
            State = State(Text(item, "status"), Text(item, "conclusion")), RunnerName = string.IsNullOrEmpty(runner) ? null : runner,
            RunnerGroup = string.IsNullOrEmpty(group) ? null : group, RunnerKind = kind,
            CreatedAt = Date(item, "created_at"), StartedAt = Date(item, "started_at"), CompletedAt = Date(item, "completed_at"),
            Steps = item.TryGetProperty("steps", out JsonElement steps) && steps.ValueKind == JsonValueKind.Array
                ? steps.EnumerateArray().Select(step => new WorkflowStep((int)(Integer(step, "number") ?? 0), Text(step, "name") ?? "",
                    State(Text(step, "status"), Text(step, "conclusion")), Date(step, "started_at"), Date(step, "completed_at"))).ToArray() : [],
        };
    }

    internal static BuildState State(string? status, string? conclusion) => status switch
    {
        "queued" or "requested" => BuildState.Queued,
        // A pending run or job is held back by its concurrency group, not by a missing runner.
        "waiting" or "pending" => BuildState.Waiting,
        "in_progress" => BuildState.Running,
        "completed" => conclusion switch
        {
            "success" => BuildState.Succeeded,
            "failure" or "timed_out" or "startup_failure" => BuildState.Failed,
            "cancelled" => BuildState.Canceled,
            "skipped" or "neutral" or "stale" => BuildState.Skipped,
            "action_required" => BuildState.ActionRequired,
            _ => BuildState.Unknown,
        },
        _ => BuildState.Unknown,
    };

    private static string? Message(string body)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(body);
            return document.RootElement.ValueKind == JsonValueKind.Object ? Text(document.RootElement, "message") : null;
        }
        catch (JsonException) { return null; }
    }

    private static string FirstLine(string text) => text.Trim().Split('\n')[0].Trim();
    private static string? Text(JsonElement item, string name) => item.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    private static long? Integer(JsonElement item, string name) => item.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out long number) ? number : null;
    private static DateTimeOffset? Date(JsonElement item, string name) => item.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String && value.TryGetDateTimeOffset(out DateTimeOffset date) ? date : null;
    private static int? Number(string text) => int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out int number) ? number : null;

    private sealed record Answer(int Status, IReadOnlyDictionary<string, string> Headers, string Body)
    {
        /// <summary>Splits the status line, headers and body that <c>gh api --include</c> prints. Status 0 means there was no answer.</summary>
        public static Answer Parse(string output)
        {
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            int position = 0;
            string first = NextLine(output, ref position);
            string[] parts = first.Split(' ');
            if (!first.StartsWith("HTTP/", StringComparison.Ordinal) || parts.Length < 2 || Number(parts[1]) is not { } status) return new(0, headers, "");
            while (position < output.Length)
            {
                string line = NextLine(output, ref position);
                if (line.Length == 0) break;
                int colon = line.IndexOf(':', StringComparison.Ordinal);
                if (colon > 0) headers[line[..colon]] = line[(colon + 1)..].Trim();
            }
            return new(status, headers, output[position..]);
        }

        private static string NextLine(string text, ref int position)
        {
            int end = text.IndexOf('\n', position);
            string line = end < 0 ? text[position..] : text[position..end];
            position = end < 0 ? text.Length : end + 1;
            return line.TrimEnd('\r');
        }
    }
}
