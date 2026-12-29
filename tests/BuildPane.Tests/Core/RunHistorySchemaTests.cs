using BuildPane.Core.Configuration;
using BuildPane.Core.History;
using BuildPane.Core.Models;
using Microsoft.Data.Sqlite;

namespace BuildPane.Tests.Core;

public sealed class RunHistorySchemaTests : IDisposable
{
    private static readonly DateTimeOffset Start = new(2026, 12, 23, 20, 0, 0, TimeSpan.Zero);
    private readonly string root = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
    private readonly AppPaths paths;
    private readonly CancellationToken cancel = TestContext.Current.CancellationToken;

    public RunHistorySchemaTests()
    {
        paths = new(root);
        paths.EnsureCreated();
    }

    public void Dispose() => Directory.Delete(root, true);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Version_1_is_migrated_with_its_runs_by_several_stores_at_once(bool wal)
    {
        // The schema exactly as version 1 created it.
        await ExecuteAsync((wal ? "PRAGMA journal_mode=WAL;" : "PRAGMA journal_mode=DELETE;") + """
            CREATE TABLE runs (id TEXT PRIMARY KEY, runner TEXT NOT NULL, name TEXT NOT NULL, started INTEGER NOT NULL,
            completed INTEGER, result INTEGER NOT NULL, repository TEXT, workflow TEXT, jobkey TEXT, runid INTEGER, runnumber INTEGER,
            branch TEXT, sha TEXT, actor TEXT, visibility INTEGER NOT NULL, billable INTEGER, equivalent TEXT);
            CREATE INDEX runs_started ON runs(started);
            CREATE INDEX runs_repository_nocase ON runs(repository COLLATE NOCASE);
            PRAGMA user_version=1;
            """ + $"""
            INSERT INTO runs VALUES ('{Guid.NewGuid()}','r','build',{Start.UtcTicks},{Start.AddMinutes(2).UtcTicks},{(int)JobResult.Failed},
            'o/r','ci','build',7,1,'main','abc','me',{(int)RepositoryVisibility.Private},2,'3.34');
            """);
        Assert.Equal(wal ? "wal" : "delete", await ExecuteAsync("PRAGMA journal_mode"));
        SqliteRunHistoryStore[] stores = [.. Enumerable.Range(0, 6).Select(_ => new SqliteRunHistoryStore(paths))];
        try
        {
            using var start = new Barrier(stores.Length);
            var results = await Task.WhenAll(stores.Select(store => Task.Run(() =>
            {
                start.SignalAndWait(cancel);
                return store.QueryAsync(new() { RunId = 7, IncludeExcerpt = true }, cancel);
            }, cancel)));
            foreach (var result in results)
            {
                JobExecution job = Assert.Single(result);
                Assert.Equal("build", job.JobName);
                Assert.Equal(Start, job.StartedAt);
                Assert.Equal(JobResult.Failed, job.Result);
                // Minutes stay as they were calculated, whatever the multipliers are now.
                Assert.Equal(new MinutesEstimate(2, 3.34m), job.Saved);
                Assert.Null(job.FailingStep);
                Assert.Null(job.RunUrl);
                Assert.Null(job.LogExcerpt);
            }
        }
        finally { foreach (var store in stores) store.Dispose(); }
        Assert.Equal(4L, await ExecuteAsync("PRAGMA user_version"));
        Assert.Equal("wal", await ExecuteAsync("PRAGMA journal_mode"));
    }

    [Fact]
    public async Task Totals_have_the_dollars_of_priced_runs_and_count_the_others()
    {
        using var store = new SqliteRunHistoryStore(paths);
        Assert.Equal(0, (await store.SummarizeAsync(new(), cancel)).DollarsSaved);
        await store.SaveAsync(Job(JobResult.Succeeded, 0, 90) with { Saved = new(2, 4) }, cancel);
        Assert.Null((await store.SummarizeAsync(new(), cancel)).DollarsSaved);
        await store.SaveAsync(Job(JobResult.Succeeded, 5, 90) with { Repository = "o/new", Saved = new(2, 4) { Dollars = 0.012m } }, cancel);
        await store.SaveAsync(Job(JobResult.Succeeded, 10, 90) with { Repository = "o/new", Saved = new(1, 2) { Dollars = 0.5m } }, cancel);
        await store.SaveAsync(Job(JobResult.Skipped, 15, 1) with { Repository = "o/public", Saved = new(0, 0) }, cancel);
        RunHistorySummary summary = await store.SummarizeAsync(new(), cancel);
        Assert.Equal(0.512m, summary.DollarsSaved);
        Assert.Equal(1, summary.UnpricedRuns);
        Assert.Equal(0.512m, summary.Repositories.Single(repository => repository.Repository == "o/new").DollarsSaved);
        Assert.Equal(0, summary.Repositories.Single(repository => repository.Repository == "o/public").DollarsSaved);
        Assert.Null(summary.Repositories.Single(repository => repository.UnpricedRuns == 1).DollarsSaved);
    }

    [Fact]
    public async Task A_reader_blocking_the_journal_change_can_be_released_or_cancelled()
    {
        await ExecuteAsync("""
            CREATE TABLE runs (id TEXT PRIMARY KEY, runner TEXT NOT NULL, name TEXT NOT NULL, started INTEGER NOT NULL,
            completed INTEGER, result INTEGER NOT NULL, repository TEXT, workflow TEXT, jobkey TEXT, runid INTEGER, runnumber INTEGER,
            branch TEXT, sha TEXT, actor TEXT, visibility INTEGER NOT NULL, billable INTEGER, equivalent TEXT);
            PRAGMA user_version=1;
            """);
        await using var reader = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = paths.DatabaseFile, Pooling = false }.ToString());
        await reader.OpenAsync(cancel);
        await using var transaction = reader.BeginTransaction();
        await using var read = reader.CreateCommand();
        read.Transaction = transaction;
        read.CommandText = "SELECT COUNT(*) FROM runs";
        await read.ExecuteScalarAsync(cancel);
        using var store = new SqliteRunHistoryStore(paths);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        Task<IReadOnlyList<JobExecution>> migration = store.QueryAsync(new(), cancellation.Token);
        await Task.Delay(TimeSpan.FromMilliseconds(1400), cancel);
        Assert.False(migration.IsCompleted);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => migration.WaitAsync(TimeSpan.FromSeconds(5), cancel));
        Assert.Equal(1L, await ExecuteAsync("PRAGMA user_version"));
        await transaction.RollbackAsync(cancel);
        Assert.Empty(await store.QueryAsync(new(), cancel));
        Assert.Equal(4L, await ExecuteAsync("PRAGMA user_version"));
    }

    [Fact]
    public async Task A_failed_migration_leaves_version_1_untouched()
    {
        // The third new column already exists, so the migration fails after it has added two.
        await ExecuteAsync("CREATE TABLE runs (id TEXT PRIMARY KEY, runid INTEGER, excerpt TEXT); PRAGMA user_version=1;");
        using (var store = new SqliteRunHistoryStore(paths))
            await Assert.ThrowsAnyAsync<Exception>(() => store.QueryAsync(new(), cancel));
        Assert.Equal(1L, await ExecuteAsync("PRAGMA user_version"));
        Assert.Equal(3L, await ExecuteAsync("SELECT COUNT(*) FROM pragma_table_info('runs')"));
    }

    [Fact]
    public async Task Later_saves_keep_failure_data_and_only_replace_it_with_new_data()
    {
        using var store = new SqliteRunHistoryStore(paths);
        JobExecution job = Job(JobResult.Failed) with { FailingStep = "Run tests", RunUrl = "https://github.com/o/r/actions/runs/7", LogExcerpt = "boom" };
        await store.SaveAsync(job, cancel);
        await store.SaveAsync(job with { FailingStep = null, RunUrl = null, LogExcerpt = null, Branch = "main" }, cancel);
        JobExecution saved = Assert.Single(await store.QueryAsync(new() { IncludeExcerpt = true }, cancel));
        Assert.Equal("main", saved.Branch);
        Assert.Equal("Run tests", saved.FailingStep);
        Assert.Equal(job.RunUrl, saved.RunUrl);
        Assert.Equal("boom", saved.LogExcerpt);

        await store.SaveAsync(job with { FailingStep = "Deploy", LogExcerpt = "worse" }, cancel);
        saved = Assert.Single(await store.QueryAsync(new() { IncludeExcerpt = true }, cancel));
        Assert.Equal("Deploy", saved.FailingStep);
        Assert.Equal("worse", saved.LogExcerpt);

        saved = Assert.Single(await store.QueryAsync(new(), cancel));
        Assert.Equal("Deploy", saved.FailingStep);
        Assert.Null(saved.LogExcerpt);
    }

    [Fact]
    public async Task Runs_are_found_by_run_id_and_the_last_failure_by_result()
    {
        using var store = new SqliteRunHistoryStore(paths);
        await store.SaveAsync(Job(JobResult.Failed) with { JobName = "old", RunId = 1 }, cancel);
        await store.SaveAsync(Job(JobResult.Failed, 1) with { JobName = "last", RunId = 2 }, cancel);
        await store.SaveAsync(Job(JobResult.Succeeded, 2) with { JobName = "other job of the run", RunId = 2 }, cancel);
        await store.SaveAsync(Job(JobResult.Canceled, 3) with { JobName = "canceled", RunId = 3 }, cancel);
        Assert.Equal(["other job of the run", "last"], (await store.QueryAsync(new() { RunId = 2 }, cancel)).Select(job => job.JobName));
        Assert.Empty(await store.QueryAsync(new() { RunId = 9 }, cancel));
        Assert.Equal("last", Assert.Single(await store.QueryAsync(new() { Result = JobResult.Failed, Limit = 1 }, cancel)).JobName);
    }

    [Fact]
    public async Task Summaries_total_wall_clock_and_billable_minutes()
    {
        using var store = new SqliteRunHistoryStore(paths);
        await store.SaveAsync(Job(JobResult.Succeeded, 0, 90) with { Saved = new(2, 4) }, cancel);
        await store.SaveAsync(Job(JobResult.Failed, 5, 30) with { Saved = new(1, 2) }, cancel);
        await store.SaveAsync(Job(JobResult.Succeeded, 10, 10) with { Repository = "o/other", Saved = new(1, 2) }, cancel);
        await store.SaveAsync(Job(JobResult.Unknown, 15) with { CompletedAt = null }, cancel);
        RunHistorySummary summary = await store.SummarizeAsync(new(), cancel);
        Assert.Equal(TimeSpan.FromSeconds(130), summary.TotalDuration);
        RepositorySummary repository = Assert.Single(summary.Repositories, value => value.Repository == "o/r");
        Assert.Equal(TimeSpan.FromSeconds(120), repository.TotalDuration);
        Assert.Equal(3, repository.BillableMinutesSaved);
        Assert.Null(repository.DollarsSaved);
        Assert.Equal(2, repository.UnpricedRuns);
        Assert.Equal(6, repository.LinuxEquivalentMinutesSaved);
    }

    [Fact]
    public async Task Average_covers_only_completed_runs_of_the_same_job()
    {
        using var store = new SqliteRunHistoryStore(paths);
        Assert.Null(await store.AverageDurationAsync("o/r", "ci", "build", "build", cancel));
        await store.SaveAsync(Job(JobResult.Canceled, 0, 1), cancel);
        await store.SaveAsync(Job(JobResult.Skipped, 0, 1), cancel);
        await store.SaveAsync(Job(JobResult.Abandoned, 0, 1), cancel);
        await store.SaveAsync(Job(JobResult.Succeeded) with { CompletedAt = null }, cancel);
        Assert.Null(await store.AverageDurationAsync("o/r", "ci", "build", "build", cancel));

        await store.SaveAsync(Job(JobResult.Succeeded, 1, 60), cancel);
        Assert.Equal(TimeSpan.FromSeconds(60), await store.AverageDurationAsync("o/r", "ci", "build", "build", cancel));
        long? before = store.Changes;
        await store.SaveAsync(Job(JobResult.Failed, 2, 1), cancel);
        Assert.True(store.Changes > before);
        await store.SaveAsync(Job(JobResult.SucceededWithIssues, 3, 90) with { Repository = "O/R" }, cancel);
        await store.SaveAsync(Job(JobResult.Succeeded, 4, 900) with { JobKey = "deploy" }, cancel);
        await store.SaveAsync(Job(JobResult.Succeeded, 5, 900) with { Workflow = "nightly" }, cancel);
        await store.SaveAsync(Job(JobResult.Succeeded, 6, 900) with { Repository = "o/other" }, cancel);
        await store.SaveAsync(Job(JobResult.Succeeded, 7, 900) with { JobName = "build (slow)" }, cancel);
        Assert.Equal(TimeSpan.FromSeconds(75), await store.AverageDurationAsync("o/r", "ci", "build", "build", cancel));
        Assert.Equal(TimeSpan.FromSeconds(900), await store.AverageDurationAsync("o/r", "ci", "build", "build (slow)", cancel));

        for (int run = 0; run < SqliteRunHistoryStore.ComparedRuns; run++) await store.SaveAsync(Job(JobResult.Succeeded, 10 + run, 200), cancel);
        Assert.Equal(TimeSpan.FromSeconds(200), await store.AverageDurationAsync("o/r", "ci", "build", "build", cancel));
    }

    private static JobExecution Job(JobResult result, int minute = 0, int seconds = 60) => new()
    {
        Id = Guid.NewGuid(), RunnerId = "r", JobName = "build", StartedAt = Start.AddMinutes(minute),
        CompletedAt = Start.AddMinutes(minute).AddSeconds(seconds), Result = result, Repository = "o/r", Workflow = "ci", JobKey = "build",
    };

    private async Task<object?> ExecuteAsync(string sql)
    {
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = paths.DatabaseFile, Pooling = false }.ToString());
        await connection.OpenAsync(cancel);
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = sql;
        return await command.ExecuteScalarAsync(cancel);
    }
}
