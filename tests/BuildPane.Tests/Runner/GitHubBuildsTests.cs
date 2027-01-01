using System.ComponentModel;
using System.Text.Json;
using BuildPane.Core.Abstractions;
using BuildPane.Core.Configuration;
using BuildPane.Core.History;
using BuildPane.Core.Models;
using BuildPane.Core.Redaction;
using BuildPane.Runner.Builds;
using Microsoft.Extensions.Time.Testing;

namespace BuildPane.Tests.Runner;

public sealed class GitHubBuildsTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 27, 20, 0, 0, TimeSpan.Zero);
    private static readonly GitHubRepository Api = Repository("octo/api");
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("octo/api", "octo/api")]
    [InlineData("github.com/octo/api", "octo/api")]
    [InlineData("GHE.example.com/octo/api", "ghe.example.com/octo/api")]
    [InlineData("octo", null)]
    [InlineData("octo/..", null)]
    [InlineData("-X/api", null)]
    [InlineData("octo/api?x=1", null)]
    [InlineData("https://github.com/octo/api", null)]
    [InlineData(null, null)]
    public void Repositories_are_validated(string? text, string? expected)
    {
        Assert.Equal(expected is not null, GitHubRepository.TryParse(text, out GitHubRepository? repository));
        Assert.Equal(expected, repository?.ToString());
    }

    [Fact]
    public async Task Runs_are_mapped_and_an_unchanged_answer_uses_the_etag()
    {
        var gh = new Gh();
        gh.Answers["actions/runs"] = Answer(200, Runs(Run(1, "in_progress"), Run(2, "completed", "timed_out"), Run(3, "completed", "cancelled"), Run(4, "waiting"), Run(5, "mystery"), Run(6, "completed", "action_required")), "ETag: \"one\"");
        GitHubBuildsClient client = Client(gh);
        IReadOnlyList<WorkflowRun> runs = await client.GetRunsAsync(Api, Token);
        Assert.Equal([BuildState.Running, BuildState.Failed, BuildState.Canceled, BuildState.Waiting, BuildState.Unknown, BuildState.ActionRequired], runs.Select(run => run.State));
        Assert.False(runs[5].IsActive);
        Assert.Equal("https://github.com/octo/api/actions/runs/1", runs[0].Url);
        Assert.Null(runs[0].CompletedAt);
        Assert.NotNull(runs[1].CompletedAt);
        Assert.Equal("octocat", runs[0].Actor);
        Assert.Equal(["api", "--include", "--hostname", "github.com", "repos/octo/api/actions/runs?per_page=30"], gh.Calls[0]);
        Assert.Equal(new GitHubRateLimit(5000, 4000, DateTimeOffset.FromUnixTimeSeconds(1798405200)), client.RateLimit("github.com"));

        gh.Answers["actions/runs"] = new(1, "HTTP/2.0 304 Not Modified\r\nX-Ratelimit-Limit: 5000\r\nX-Ratelimit-Remaining: 3999\r\nX-Ratelimit-Reset: 1798405200\r\n\r\n", "gh: HTTP 304");
        Assert.Equal(runs, await client.GetRunsAsync(Api, Token));
        Assert.Contains("If-None-Match: \"one\"", gh.Calls[1]);
        Assert.Equal(3999, client.RateLimit("github.com")!.Remaining);
    }

    [Fact]
    public async Task A_job_log_is_cleaned_and_masked()
    {
        const string secret = "ghp_abcdefghijklmnopqrstuvwxyz0123456789", keyLine = "MIIEowIBAAKCAQEAxJx3k1mS2v5p8y7A1b2C3d4E5f6G7h8I";
        var gh = new Gh();
        gh.Answers["actions/jobs/9/logs"] = new(0, "HTTP/1.1 200 OK\r\nContent-Type: text/plain\r\n\r\n\ufeff2026-12-27T19:00:00.1234567Z ##[group]Run make\r\n" +
            "2026-12-27T19:00:01.0000000Z \u001b[31mtoken\u001b[0m " + secret + "\n\nsecond line\u0007\n" +
            "2026-12-27T19:00:02.0000000Z -----BEGIN PRIVATE KEY-----\n2026-12-27T19:00:02.0000000Z " + keyLine + "\n2026-12-27T19:00:02.0000000Z -----END PRIVATE KEY-----\n" +
            "2026-12-27T19:00:03.0000000Z ##[error]Process completed with exit code 2.\n", "");
        IReadOnlyList<JobLogLine> lines = (await Client(gh).GetJobLogAsync(Api, 9, Token))!;
        Assert.Equal(["api", "--include", "--hostname", "github.com", "repos/octo/api/actions/jobs/9/logs"], gh.Calls[0]);
        Assert.Equal(8, lines.Count);
        Assert.Equal((1, "##[group]Run make"), (lines[0].Number, lines[0].Text));
        Assert.Equal(new DateTimeOffset(2026, 12, 27, 19, 0, 0, TimeSpan.Zero).AddTicks(1234567), lines[0].Time);
        Assert.StartsWith("token ", lines[1].Text);
        Assert.Equal((lines[1].Time, "second line"), (lines[3].Time, lines[3].Text));
        Assert.True(lines[7].IsError);
        string all = string.Join('\n', lines);
        Assert.DoesNotContain(secret, all);
        Assert.DoesNotContain(keyLine, all);
        Assert.DoesNotContain('\u001b', all);
    }

    [Theory]
    [InlineData(410, "{\"message\":\"Server Error\"}", true)]
    [InlineData(404, "\ufeff<?xml version=\"1.0\"?><Error><Code>BlobNotFound</Code></Error>", true)]
    [InlineData(403, "{\"message\":\"Must have admin rights to Repository.\"}", false)]
    [InlineData(503, "", false)]
    public async Task A_missing_log_is_no_error_but_missing_rights_are(int status, string body, bool missing)
    {
        var gh = new Gh();
        gh.Answers["logs"] = Answer(status, body);
        if (missing) Assert.Null(await Client(gh).GetJobLogAsync(Api, 9, Token));
        else Assert.Equal(status == 403 ? BuildsErrorKind.NoAccess : BuildsErrorKind.Unreachable, (await Assert.ThrowsAsync<BuildsException>(() => Client(gh).GetJobLogAsync(Api, 9, Token))).Error.Kind);
    }

    [Fact]
    public async Task A_large_job_log_is_read_completely()
    {
        var gh = new Gh();
        gh.Answers["logs"] = Answer(200, string.Concat(Enumerable.Range(1, 100_000).Select(number => $"2026-12-27T19:00:00.0000000Z src/module{number}/file.cs({number},12): warning CS0168: The variable is declared but never used\n")));
        IReadOnlyList<JobLogLine> lines = (await Client(gh).GetJobLogAsync(Api, 9, Token))!;
        Assert.Equal(100_000, lines.Count);
        Assert.Contains("module100000", lines[^1].Text);
    }

    [Fact]
    public async Task Jobs_follow_pages_and_tell_hosted_from_self_hosted_runners()
    {
        var gh = new Gh();
        gh.Answers["&page=1"] = Answer(200, Jobs(Enumerable.Range(1, 100).Select(id => Job(id, "GitHub Actions 7", "GitHub Actions", "ubuntu-latest"))));
        gh.Answers["&page=2"] = Answer(200, Jobs([Job(101, "PC", "Default", "self-hosted", "Windows"), Job(102, "", "", "macos-latest")]));
        IReadOnlyList<WorkflowJob> jobs = await Client(gh).GetJobsAsync(Api, 9, Token);
        Assert.Equal(102, jobs.Count);
        Assert.Equal(BuildRunnerKind.GitHubHosted, jobs[0].RunnerKind);
        Assert.Equal(BuildRunnerKind.OtherSelfHosted, jobs[100].RunnerKind);
        Assert.Equal(BuildRunnerKind.None, jobs[101].RunnerKind);
        Assert.Null(jobs[101].RunnerName);
        Assert.Equal("Build", Assert.Single(jobs[0].Steps).Name);
        Assert.Equal("https://github.com/octo/api/actions/runs/9/job/1", jobs[0].Url);
    }

    public static TheoryData<string, int, string, BuildsErrorKind> Failures => new()
    {
        { "", 4, "To get started with GitHub CLI, please run:  gh auth login", BuildsErrorKind.NotAuthenticated },
        { "HTTP/2.0 401 Unauthorized\r\n\r\n{\"message\":\"Bad credentials\"}", 1, "", BuildsErrorKind.NotAuthenticated },
        { "HTTP/2.0 404 Not Found\r\n\r\n{\"message\":\"Not Found\"}", 1, "", BuildsErrorKind.NoAccess },
        { "HTTP/2.0 403 Forbidden\r\n\r\n{\"message\":\"Resource not accessible\"}", 1, "", BuildsErrorKind.NoAccess },
        { "HTTP/2.0 403 Forbidden\r\nRetry-After: 90\r\n\r\n{\"message\":\"slow down\"}", 1, "", BuildsErrorKind.RateLimited },
        { "HTTP/2.0 429 Too Many Requests\r\n\r\n{}", 1, "", BuildsErrorKind.RateLimited },
        { "HTTP/2.0 502 Bad Gateway\r\n\r\n<html>", 1, "", BuildsErrorKind.Unreachable },
        { "", 1, "Get \"https://api.github.com\": dial tcp: lookup failed", BuildsErrorKind.Unreachable },
        { "HTTP/2.0 409 Conflict\r\n\r\n{\"message\":\"Cannot cancel a workflow run that is completed.\"}", 1, "", BuildsErrorKind.Other },
        { "HTTP/2.0 200 OK\r\n\r\nnot json", 0, "", BuildsErrorKind.Other },
        { "HTTP/2.0 200 OK\r\n\r\n{\"workflow_runs\":[{\"id\":\"x\"}]}", 0, "", BuildsErrorKind.Other },
    };

    [Theory]
    [MemberData(nameof(Failures))]
    public async Task Failures_are_classified(string output, int exitCode, string error, BuildsErrorKind expected)
    {
        var gh = new Gh();
        gh.Answers["actions/runs"] = new(exitCode, output, error);
        GitHubBuildsClient client = Client(gh);
        BuildsException failure = await Assert.ThrowsAsync<BuildsException>(() => client.GetRunsAsync(Api, Token));
        Assert.Equal(expected, failure.Error.Kind);
        Assert.Equal(failure.Error.RetryAt, client.RetryAt(Api.Host));
        Assert.Equal(output.Contains("Retry-After", StringComparison.Ordinal) ? Now.AddSeconds(90) : expected == BuildsErrorKind.RateLimited ? Now.AddMinutes(1) : null, failure.Error.RetryAt);
    }

    [Fact]
    public async Task Missing_gh_and_timeouts_are_reported()
    {
        var gh = new Gh { Failure = new Win32Exception(2) };
        Assert.Equal(BuildsErrorKind.NotInstalled, (await Assert.ThrowsAsync<BuildsException>(() => Client(gh).GetRunsAsync(Api, Token))).Error.Kind);
        gh.Failure = new TimeoutException();
        Assert.Equal(BuildsErrorKind.Unreachable, (await Assert.ThrowsAsync<BuildsException>(() => Client(gh).GetRunsAsync(Api, Token))).Error.Kind);
    }

    [Fact]
    public async Task Rerun_and_cancel_post_to_the_run()
    {
        var gh = new Gh();
        gh.Answers["actions/runs"] = Answer(202, "{}");
        await Client(gh).RerunFailedJobsAsync(Repository("ghe.example.com/octo/api"), 42, Token);
        await Client(gh).CancelRunAsync(Api, 42, Token);
        Assert.Equal(["api", "--include", "--hostname", "ghe.example.com", "-X", "POST", "repos/octo/api/actions/runs/42/rerun-failed-jobs"], gh.Calls[0]);
        Assert.Equal(["api", "--include", "--hostname", "github.com", "-X", "POST", "repos/octo/api/actions/runs/42/cancel"], gh.Calls[1]);
    }

    [Fact]
    public void Targets_cover_runner_repositories_settings_and_organization_history()
    {
        var config = new BuildPaneConfig
        {
            Runners = [Runner("one", "octo/api"), Runner("two", "OCTO/API"), Runner("off", "octo/off") with { Enabled = false }, Runner("org", "acme") with { Scope = RunnerScope.Organization }],
            Settings = new() { Repositories = ["octo/web", "octo/api"] },
        };
        BuildTargets targets = BuildTargets.From(config, [new("acme/a", 1, 1, 0, TimeSpan.Zero, 0), new("acme/b", 5, 5, 0, TimeSpan.Zero, 0), new("acmecorp/c", 9, 9, 0, TimeSpan.Zero, 0)]);
        Assert.Equal(["octo/api", "acme/b", "acme/a", "octo/web"], targets.Repositories.Select(repository => repository.ToString()));

        RunnerProfile organization = Runner("org", "acme") with { Scope = RunnerScope.Organization };
        targets = BuildTargets.From(new() { Runners = [organization, organization with { Id = "org2", Name = "org2" }], Settings = new() { Repositories = ["acme/b"] } },
            [new("acme/a", 1, 1, 0, TimeSpan.Zero, 0), new("acme/b", 5, 5, 0, TimeSpan.Zero, 0)]);
        Assert.Equal("acme/a", Assert.Single(targets.FromHistory).ToString());
        targets = BuildTargets.From(config, []);

        var job = new WorkflowJob { Id = 1, RunId = 1, Repository = Repository("acme/a"), Name = "j", State = BuildState.Running, RunnerName = "ORG", RunnerKind = BuildRunnerKind.OtherSelfHosted };
        Assert.Equal((BuildRunnerKind.Local, "org"), (targets.Classify(job).RunnerKind, targets.Classify(job).RunnerId));
        Assert.Equal(BuildRunnerKind.OtherSelfHosted, targets.Classify(job with { RunnerName = "one" }).RunnerKind);
        Assert.Equal(BuildRunnerKind.OtherSelfHosted, targets.Classify(job with { Repository = Repository("ghe.example.com/acme/a") }).RunnerKind);
        Assert.Equal(BuildRunnerKind.GitHubHosted, targets.Classify(job with { RunnerKind = BuildRunnerKind.GitHubHosted }).RunnerKind);
    }

    [Fact]
    public async Task Unreadable_history_costs_only_the_organization_repositories()
    {
        string root = Path.Combine(Path.GetTempPath(), $"buildpane-builds-{Guid.NewGuid():N}");
        try
        {
            var paths = new AppPaths(root);
            var store = new JsonConfigStore(paths);
            await store.UpdateAsync(config => config with { Runners = [Runner("one", "octo/api"), Runner("org", "acme") with { Scope = RunnerScope.Organization }] }, Token);
            // A folder in place of the database makes SQLite fail.
            Directory.CreateDirectory(paths.DatabaseFile);
            using var history = new SqliteRunHistoryStore(paths);
            BuildsSnapshot snapshot = await new BuildsMonitor(new FakeBuilds(), token => BuildTargets.LoadAsync(store, history, token), new FakeTimeProvider(Now)).FetchAsync(Token);
            Assert.Equal(1, snapshot.RepositoryCount);
            Assert.Contains("history could not be read", Assert.Single(snapshot.Errors).Message);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task A_missing_configuration_keeps_the_builds_and_a_removed_runner_stays_local()
    {
        string root = Path.Combine(Path.GetTempPath(), $"buildpane-builds-{Guid.NewGuid():N}");
        try
        {
            var paths = new AppPaths(root);
            var store = new JsonConfigStore(paths);
            using var history = new SqliteRunHistoryStore(paths);
            var client = new FakeBuilds();
            client.Runs[Api] = [Build(1, BuildState.Running, 1)];
            Func<CancellationToken, Task<BuildTargets>> load = BuildTargets.Loader(store, history, paths);
            var monitor = new BuildsMonitor(client, load, new FakeTimeProvider(Now));
            Assert.Empty((await monitor.FetchAsync(Token)).Errors);
            await store.UpdateAsync(config => config with { Runners = [Runner("one", "octo/api"), Runner("two", "octo/api")] }, Token);
            Assert.Single((await monitor.FetchAsync(Token)).Runs);
            File.Delete(paths.ConfigFile);
            BuildsSnapshot snapshot = await monitor.FetchAsync(Token);
            Assert.Single(snapshot.Runs);
            Assert.Contains("is missing", Assert.Single(snapshot.Errors).Message);

            await store.UpdateAsync(config => config with { Runners = [Runner("two", "octo/api") with { Enabled = false }] }, Token);
            BuildTargets targets = await load(Token);
            Assert.Empty(targets.Runners);
            var job = new WorkflowJob { Id = 1, RunId = 1, Repository = Api, Name = "j", State = BuildState.Running, RunnerName = "one", RunnerKind = BuildRunnerKind.OtherSelfHosted };
            Assert.Equal("one", targets.Classify(job).RunnerId);
            Assert.Equal("two", targets.Classify(job with { RunnerName = "two" }).RunnerId);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Active_runs_are_asked_for_by_status()
    {
        var gh = new Gh();
        gh.Answers["status=queued"] = Answer(200, Runs(Run(1, "queued"), Run(2, "queued")));
        gh.Answers["status=in_progress"] = Answer(200, Runs(Run(2, "in_progress")));
        gh.Answers["status=waiting"] = Answer(200, Runs(Run(3, "completed", "success")));
        gh.Answers["status=pending"] = Answer(200, Runs(Run(4, "pending")));
        gh.Answers["status=requested"] = Answer(200, Runs(Run(5, "requested")));
        Assert.Equal([(1, BuildState.Queued), (2, BuildState.Running), (4, BuildState.Waiting), (5, BuildState.Queued)],
            (await Client(gh).GetActiveRunsAsync(Api, Token)).OrderBy(run => run.Id).Select(run => (run.Id, run.State)));
    }

    [Fact]
    public async Task Monitor_orders_runs_keeps_them_through_an_outage_and_drops_repositories_out_of_reach()
    {
        var client = new FakeBuilds();
        GitHubRepository web = Repository("octo/web");
        client.Runs[Api] = [Build(1, BuildState.Succeeded, 1), Build(2, BuildState.Queued, 60)];
        client.Runs[web] = [Build(3, BuildState.Failed, 5, web)];
        var monitor = Monitor(client, new FakeTimeProvider(Now), Api, web);
        Assert.Equal([2, 1, 3], (await monitor.FetchAsync(Token)).Runs.Select(run => run.Id));
        client.Errors[Api] = new(BuildsErrorKind.Unreachable, "offline", Api);
        client.Errors[web] = new(BuildsErrorKind.NoAccess, "gone", web);
        BuildsSnapshot snapshot = await monitor.FetchAsync(Token);
        Assert.Equal([2, 1], snapshot.Runs.Select(run => run.Id));
        Assert.Equal(2, snapshot.Errors.Count);
        Assert.Equal(Now, snapshot.UpdatedAt);
    }

    [Fact]
    public async Task Monitor_slows_down_when_idle_or_with_many_repositories_and_pauses_before_the_limit()
    {
        var time = new FakeTimeProvider(Now);
        var client = new FakeBuilds();
        client.Runs[Api] = [Build(1, BuildState.Running, 1)];
        var monitor = Monitor(client, time, Api);
        await monitor.FetchAsync(Token);
        Assert.Equal(BuildsMonitor.ActiveInterval, monitor.Interval());
        client.Runs[Api] = [Build(1, BuildState.Succeeded, 1)];
        await monitor.FetchAsync(Token);
        Assert.Equal(BuildsMonitor.IdleInterval, monitor.Interval());

        GitHubRepository[] many = Enumerable.Range(0, 100).Select(index => Repository($"octo/r{index}")).ToArray();
        monitor = Monitor(client, time, many);
        await monitor.FetchAsync(Token);
        Assert.Equal(TimeSpan.FromHours(100 / 1250d), monitor.Interval());

        client.Limit = new(5000, 500, Now.AddMinutes(20));
        monitor = Monitor(client, time, Api);
        int calls = client.Calls;
        BuildsError paused = Assert.Single((await monitor.FetchAsync(Token)).Errors);
        Assert.Equal((BuildsErrorKind.RateLimited, Now.AddMinutes(20)), (paused.Kind, paused.RetryAt));
        Assert.Equal(calls, client.Calls);
        time.Advance(TimeSpan.FromMinutes(20));
        Assert.Empty((await monitor.FetchAsync(Token)).Errors);
    }

    [Fact]
    public async Task Monitor_loop_polls_on_schedule_follows_an_opened_run_and_refreshes_on_request()
    {
        var time = new FakeTimeProvider(Now);
        var client = new FakeBuilds();
        client.Runs[Api] = [Build(1, BuildState.Running, 1)];
        client.Jobs = [Hosted(BuildState.Running)];
        var monitor = Monitor(client, time, Api);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        Task running = monitor.RunAsync(stop.Token);
        await Until(() => monitor.Current.Loaded);
        Assert.Equal((1, 0), (client.RunCalls, client.JobCalls));

        monitor.Open(monitor.Current.Runs[0]);
        await Until(() => monitor.Current.JobsRunId == 1);
        Assert.Equal((1, 1), (client.RunCalls, client.JobCalls));
        await Until(() => { time.Advance(TimeSpan.FromSeconds(1)); return client.JobCalls >= 2; });
        await Until(() => { time.Advance(TimeSpan.FromSeconds(1)); return client.RunCalls >= 2; });

        client.Jobs = [Hosted(BuildState.Succeeded)];
        client.Runs[Api] = [Build(1, BuildState.Succeeded, 1)];
        monitor.Refresh();
        await Until(() => monitor.Current.Runs[0].State == BuildState.Succeeded && monitor.Current.Jobs[0].State == BuildState.Succeeded);
        await Task.Delay(50, Token);
        int jobs = client.JobCalls;
        for (int second = 0; second < 40; second++) { time.Advance(TimeSpan.FromSeconds(1)); await Task.Delay(1, Token); }
        Assert.Equal(jobs, client.JobCalls);

        // A rerun starts the same run again, so its jobs are followed again.
        client.Runs[Api] = [Build(1, BuildState.Queued, 1) with { Attempt = 2 }];
        monitor.Refresh();
        await Until(() => client.JobCalls > jobs);
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
    }

    [Fact]
    public async Task Active_runs_older_than_the_newest_page_are_found_once_a_minute()
    {
        var time = new FakeTimeProvider(Now);
        var client = new FakeBuilds { Older = [Build(500, BuildState.Queued, 600)] };
        client.Runs[Api] = [.. Enumerable.Range(1, 30).Select(id => Build(id, BuildState.Succeeded, id))];
        var monitor = Monitor(client, time, Api);
        BuildsSnapshot snapshot = await monitor.FetchAsync(Token);
        Assert.Equal((31, 500), (snapshot.Runs.Count, snapshot.Runs[0].Id));
        Assert.Equal(BuildsMonitor.ActiveInterval, monitor.Interval());
        await monitor.FetchAsync(Token);
        Assert.Equal(1, client.OlderCalls);
        time.Advance(BuildsMonitor.OlderActiveInterval);
        client.Older = [];
        Assert.Equal(30, (await monitor.FetchAsync(Token)).Runs.Count);
        client.Runs[Api] = [Build(1, BuildState.Succeeded, 1)];
        await monitor.FetchAsync(Token);
        Assert.Equal(2, client.OlderCalls);
    }

    [Fact]
    public async Task Refresh_asks_again_for_older_runs()
    {
        var client = new FakeBuilds { Older = [Build(500, BuildState.Queued, 600)] };
        client.Runs[Api] = [.. Enumerable.Range(1, 30).Select(id => Build(id, BuildState.Succeeded, id))];
        var monitor = Monitor(client, new FakeTimeProvider(Now), Api);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        Task running = monitor.RunAsync(stop.Token);
        await Until(() => monitor.Current.Runs.Any(run => run.Id == 500));
        client.Older = [];
        monitor.Refresh();
        await Until(() => monitor.Current.Runs.All(run => run.Id != 500));
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
    }

    [Fact]
    public async Task An_opened_run_that_left_the_list_is_followed_to_its_end()
    {
        var time = new FakeTimeProvider(Now);
        var client = new FakeBuilds { Jobs = [Hosted(BuildState.Running)] };
        client.Runs[Api] = [Build(1, BuildState.Running, 1)];
        var monitor = Monitor(client, time, Api);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        Task running = monitor.RunAsync(stop.Token);
        await Until(() => monitor.Current.Loaded);
        monitor.Open(monitor.Current.Runs[0]);
        await Until(() => monitor.Current.JobsRunId == 1);
        client.Runs[Api] = [Build(2, BuildState.Succeeded, 0)];
        client.Single = Build(1, BuildState.Succeeded, 1);
        client.Jobs = [Hosted(BuildState.Succeeded)];
        monitor.Refresh();
        await Until(() => monitor.Current.Runs.Any(run => run is { Id: 1, State: BuildState.Succeeded }) && monitor.Current.Jobs[0].State == BuildState.Succeeded);
        client.Single = null;
        monitor.Refresh();
        await Until(() => monitor.Current.Runs.All(run => run.Id != 1));
        Assert.Empty(monitor.Current.Errors);
        Assert.Equal(2, Assert.Single(monitor.Current.Runs).Id);
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
    }

    [Fact]
    public async Task A_requested_pause_is_obeyed_and_an_unreadable_repository_does_not_slow_the_others()
    {
        var time = new FakeTimeProvider(Now);
        var client = new FakeBuilds();
        client.Errors[Api] = new(BuildsErrorKind.RateLimited, "slow down", Api, Now.AddMinutes(10));
        var monitor = Monitor(client, time, Api);
        await monitor.FetchAsync(Token);
        int calls = client.Calls;
        Assert.Equal(Now.AddMinutes(10), Assert.Single((await monitor.FetchAsync(Token)).Errors).RetryAt);
        Assert.Equal(calls, client.Calls);
        client.Errors.Clear();
        time.Advance(TimeSpan.FromMinutes(10));
        Assert.Empty((await monitor.FetchAsync(Token)).Errors);

        GitHubRepository web = Repository("octo/web");
        client.Errors[Api] = new(BuildsErrorKind.NoAccess, "gone", Api);
        client.Runs[web] = [Build(1, BuildState.Running, 1, web)];
        monitor = Monitor(client, time, Api, web);
        Assert.Single((await monitor.FetchAsync(Token)).Errors);
        Assert.Equal(BuildsMonitor.ActiveInterval, monitor.Interval());
        monitor = new(client, _ => Task.FromResult(new BuildTargets([Api, web], []) { FromHistory = new HashSet<GitHubRepository> { Api } }), time);
        Assert.Empty((await monitor.FetchAsync(Token)).Errors);
    }

    [Fact]
    public async Task A_failing_round_is_shown_and_the_next_one_recovers()
    {
        var time = new FakeTimeProvider(Now);
        bool fail = true;
        var monitor = new BuildsMonitor(new FakeBuilds(), _ => fail ? throw new InvalidOperationException("locked") : Task.FromResult(new BuildTargets([Api], [])), time);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        Task running = monitor.RunAsync(stop.Token);
        await Until(() => monitor.Current.Loaded);
        Assert.Equal("locked", Assert.Single(monitor.Current.Errors).Message);
        fail = false;
        await Until(() => { time.Advance(TimeSpan.FromSeconds(5)); return monitor.Current.Errors.Count == 0; });
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
    }

    [Fact]
    public async Task Queued_jobs_are_looked_up_once_a_minute_and_their_alerts_clear()
    {
        var time = new FakeTimeProvider(Now);
        var client = new FakeBuilds { Jobs = [Hosted(BuildState.Queued) with { RunnerKind = BuildRunnerKind.None, Labels = ["self-hosted"], CreatedAt = Now.AddMinutes(-20) }, Hosted(BuildState.Running) with { Id = 2 }] };
        client.Runs[Api] = [Build(1, BuildState.Running, 20), Build(2, BuildState.Queued, 5), Build(3, BuildState.Succeeded, 30), Build(4, BuildState.Waiting, 30)];
        var monitor = new BuildsMonitor(client, _ => Task.FromResult(new BuildTargets([Api], [Runner("pc", "octo/api")])), time);
        await monitor.FetchAsync(Token);
        Assert.Empty(monitor.Current.QueuedJobs);
        BuildsSnapshot snapshot = await monitor.FetchQueueAsync(Token);
        // Only the run that has been active for long enough was asked about.
        Assert.Equal(1, Assert.Single(snapshot.QueuedJobs).Id);
        Assert.Null(snapshot.QueueError);
        client.JobsFailure = new(BuildsErrorKind.Unreachable, "offline", Api);
        snapshot = await monitor.FetchQueueAsync(Token);
        Assert.Equal((0, "offline"), (snapshot.QueuedJobs.Count, snapshot.QueueError?.Message));
        client.JobsFailure = null;
        await monitor.FetchQueueAsync(Token);
        var listening = new RunnerState { RunnerId = "pc", Name = "pc", Target = "octo/api", Status = RunnerStatus.Listening, ChangedAt = Now.AddHours(-1) };
        Assert.Equal(JobAlertKind.Waiting, Assert.Single(monitor.QueueAlerts([listening])).Kind);
        Assert.Empty(monitor.QueueAlerts([listening with { Status = RunnerStatus.Busy }]));
        client.Runs[Api] = [Build(1, BuildState.Canceled, 20)];
        await monitor.FetchAsync(Token);
        Assert.Empty(monitor.QueueAlerts([listening]));

        client.Runs[Api] = [Build(1, BuildState.Running, 20)];
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        Task running = monitor.RunAsync(stop.Token);
        await Until(() => monitor.QueueAlerts([listening]).Count == 1);
        client.Jobs = [Hosted(BuildState.Running)];
        await Until(() => { time.Advance(TimeSpan.FromSeconds(5)); return monitor.Current.QueuedJobs.Count == 0; });
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
    }

    [Fact]
    public async Task Turned_off_queue_alerts_cost_no_requests()
    {
        var client = new FakeBuilds { Jobs = [Hosted(BuildState.Queued)] };
        client.Runs[Api] = [Build(1, BuildState.Queued, 60)];
        var monitor = new BuildsMonitor(client, _ => Task.FromResult(new BuildTargets([Api], []) { Alerts = new() { WaitingMinutes = 0 } }), new FakeTimeProvider(Now));
        Assert.Empty((await monitor.FetchQueueAsync(Token)).QueuedJobs);
    }

    private static async Task Until(Func<bool> condition)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        while (!condition()) await Task.Delay(5, timeout.Token);
    }

    private static BuildsMonitor Monitor(FakeBuilds client, TimeProvider time, params GitHubRepository[] repositories) =>
        new(client, _ => Task.FromResult(new BuildTargets(repositories, [])), time);
    private static GitHubBuildsClient Client(Gh gh) => new(gh, new SecretRedactor(), new FakeTimeProvider(Now));
    private static GitHubRepository Repository(string text) => GitHubRepository.TryParse(text, out GitHubRepository? repository) ? repository : throw new ArgumentException(text);
    private static RunnerProfile Runner(string id, string target) => new() { Id = id, Name = id, Scope = RunnerScope.Repository, Target = target, InstallDirectory = Path.GetFullPath("/r/" + id) };
    private static WorkflowRun Build(long id, BuildState state, int minutes, GitHubRepository? repository = null) =>
        new() { Id = id, Repository = repository ?? Api, State = state, CreatedAt = Now.AddMinutes(-minutes) };
    private static WorkflowJob Hosted(BuildState state) => new() { Id = 1, RunId = 1, Repository = Api, Name = "build", State = state, RunnerKind = BuildRunnerKind.GitHubHosted };

    private static ProcessResult Answer(int status, string body, string header = "X-Test: 1") => new(status < 300 ? 0 : 1,
        $"HTTP/2.0 {status} X\r\n{header}\r\nX-Ratelimit-Limit: 5000\r\nX-Ratelimit-Remaining: 4000\r\nX-Ratelimit-Reset: 1798405200\r\n\r\n{body}", "");
    private static string Runs(params object[] runs) => JsonSerializer.Serialize(new { total_count = runs.Length, workflow_runs = runs });
    private static object Run(long id, string status, string? conclusion = null) => new
    {
        id, status, conclusion, name = "CI", display_title = "Fix it", head_branch = "dev", @event = "push", actor = new { login = "octocat" }, run_number = 7, run_attempt = 1,
        created_at = "2026-12-27T19:00:00Z", run_started_at = "2026-12-27T19:00:05Z", updated_at = "2026-12-27T19:10:00Z",
    };
    private static string Jobs(IEnumerable<object> jobs) => JsonSerializer.Serialize(new { jobs });
    private static object Job(long id, string runner, string group, params string[] labels) => new
    {
        id, name = "job " + id, status = "in_progress", conclusion = (string?)null, runner_name = runner, runner_group_name = group, labels, started_at = "2026-12-27T19:00:05Z",
        steps = new[] { new { number = 1, name = "Build", status = "in_progress", conclusion = (string?)null, started_at = "2026-12-27T19:00:06Z", completed_at = (string?)null } },
    };

    private sealed class Gh : IProcessRunner
    {
        internal Dictionary<string, ProcessResult> Answers { get; } = [];
        internal List<IReadOnlyList<string>> Calls { get; } = [];
        internal Exception? Failure { get; set; }
        public Task<ProcessResult> RunAsync(ProcessSpec spec, TimeSpan timeout, CancellationToken cancellationToken = default)
        {
            Assert.Equal("gh", spec.FileName);
            Calls.Add(spec.Arguments);
            return Failure is not null ? Task.FromException<ProcessResult>(Failure)
                : Task.FromResult(Answers.First(pair => spec.Arguments[^1].Contains(pair.Key, StringComparison.Ordinal)).Value);
        }
        public IManagedProcess Start(ProcessSpec spec) => throw new NotSupportedException();
        public int StartDetached(ProcessSpec spec) => throw new NotSupportedException();
    }

    private sealed class FakeBuilds : IBuildsClient
    {
        private int runCalls, jobCalls;
        internal System.Collections.Concurrent.ConcurrentDictionary<GitHubRepository, IReadOnlyList<WorkflowRun>> Runs { get; } = [];
        internal Dictionary<GitHubRepository, BuildsError> Errors { get; } = [];
        internal IReadOnlyList<WorkflowJob> Jobs { get; set; } = [];
        internal GitHubRateLimit? Limit { get; set; }
        internal int RunCalls => Volatile.Read(ref runCalls);
        internal int JobCalls => Volatile.Read(ref jobCalls);
        internal int Calls => RunCalls + JobCalls;
        public Task<IReadOnlyList<WorkflowRun>> GetRunsAsync(GitHubRepository repository, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref runCalls);
            return Errors.TryGetValue(repository, out BuildsError? error) ? Task.FromException<IReadOnlyList<WorkflowRun>>(new BuildsException(error))
                : Task.FromResult(Runs.GetValueOrDefault(repository) ?? []);
        }
        internal IReadOnlyList<WorkflowRun> Older { get; set; } = [];
        internal int OlderCalls { get; private set; }
        public Task<IReadOnlyList<WorkflowRun>> GetActiveRunsAsync(GitHubRepository repository, CancellationToken cancellationToken = default)
        {
            OlderCalls++;
            return Task.FromResult(Older);
        }
        public Task<IReadOnlyList<JobLogLine>?> GetJobLogAsync(GitHubRepository repository, long jobId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        internal BuildsError? JobsFailure { get; set; }
        internal WorkflowRun? Single { get; set; }
        public Task<WorkflowRun> GetRunAsync(GitHubRepository repository, long runId, CancellationToken cancellationToken = default) =>
            Single is { } run ? Task.FromResult(run) : throw new BuildsException(new(BuildsErrorKind.NoAccess, "gone", repository));
        public Task<IReadOnlyList<WorkflowJob>> GetJobsAsync(GitHubRepository repository, long runId, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref jobCalls);
            if (JobsFailure is { } failure) throw new BuildsException(failure);
            return Task.FromResult(Jobs);
        }
        public Task RerunFailedJobsAsync(GitHubRepository repository, long runId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task CancelRunAsync(GitHubRepository repository, long runId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public GitHubRateLimit? RateLimit(string host) => Limit;
        public DateTimeOffset? RetryAt(string host) => Errors.Values.Append(JobsFailure).Max(error => error?.RetryAt);
    }
}
