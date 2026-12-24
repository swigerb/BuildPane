using BuildPane.Core.Configuration;
using BuildPane.Core.History;
using BuildPane.Core.Models;
using Microsoft.Data.Sqlite;

namespace BuildPane.Tests.Core;

public sealed class SqliteRunHistoryStoreTests
{
    [Fact]
    public async Task Exact_id_query_loads_only_the_selected_excerpt()
    {
        string root = Path.Combine(Path.GetTempPath(), "bp-history-" + Guid.NewGuid().ToString("N"));
        try
        {
            using var store = new SqliteRunHistoryStore(new AppPaths(root));
            var first = new JobExecution { Id = Guid.NewGuid(), RunnerId = "r", JobName = "first", StartedAt = DateTimeOffset.UtcNow, Result = JobResult.Failed, RunId = 42, LogExcerpt = "selected" };
            var second = first with { Id = Guid.NewGuid(), JobName = "second", LogExcerpt = "not selected" };
            await store.SaveAsync(first, TestContext.Current.CancellationToken);
            await store.SaveAsync(second, TestContext.Current.CancellationToken);
            var job = Assert.Single(await store.QueryAsync(new() { Id = first.Id, IncludeExcerpt = true }, TestContext.Current.CancellationToken));
            Assert.Equal("selected", job.LogExcerpt);
            Assert.Null(Assert.Single(await store.QueryAsync(new() { Id = first.Id }, TestContext.Current.CancellationToken)).LogExcerpt);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Failed_initialization_releases_the_connection()
    {
        string root = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        var paths = new AppPaths(root);
        paths.EnsureCreated();
        try
        {
            await using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = paths.DatabaseFile, Pooling = false }.ToString()))
            {
                await connection.OpenAsync(TestContext.Current.CancellationToken);
                await using SqliteCommand command = connection.CreateCommand();
                command.CommandText = "PRAGMA user_version=3";
                await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
            }
            using var store = new SqliteRunHistoryStore(paths);
            InvalidOperationException error = await Assert.ThrowsAsync<InvalidOperationException>(() => store.QueryAsync(new(), TestContext.Current.CancellationToken));
            Assert.Contains("newer", error.Message);
            File.Delete(paths.DatabaseFile);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Filters_and_groups_repositories_case_insensitively_and_sets_schema_version()
    {
        string root = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        var paths = new AppPaths(root);
        try
        {
            using var store = new SqliteRunHistoryStore(paths);
            DateTimeOffset start = DateTimeOffset.UtcNow;
            var job = new JobExecution { Id = Guid.NewGuid(), RunnerId = "r", JobName = "j", StartedAt = start, Result = JobResult.Succeeded, Repository = "Owner/Repo" };
            await store.SaveAsync(job, TestContext.Current.CancellationToken);
            await store.SaveAsync(job with { Id = Guid.NewGuid(), Repository = "owner/repo" }, TestContext.Current.CancellationToken);
            Assert.Equal(2, (await store.QueryAsync(new() { Repository = "OWNER/REPO" }, TestContext.Current.CancellationToken)).Count);
            RepositorySummary group = Assert.Single((await store.SummarizeAsync(new(), TestContext.Current.CancellationToken)).Repositories);
            Assert.Equal(2, group.TotalRuns);
            await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = paths.DatabaseFile, Pooling = false }.ToString());
            await connection.OpenAsync(TestContext.Current.CancellationToken);
            await using SqliteCommand command = connection.CreateCommand();
            command.CommandText = "PRAGMA user_version";
            Assert.Equal(2L, await command.ExecuteScalarAsync(TestContext.Current.CancellationToken));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Upsert_filter_summary_and_prune_work()
    {
        string root = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        var paths = new AppPaths(root);
        try
        {
            using var store = new SqliteRunHistoryStore(paths);
            DateTimeOffset start = DateTimeOffset.UtcNow;
            var job = new JobExecution { Id = Guid.NewGuid(), RunnerId = "r", JobName = "j", StartedAt = start, CompletedAt = start.AddMinutes(2), Result = JobResult.Succeeded, Repository = "o/r", Saved = new(2, 3.34m) };
            await store.SaveAsync(job, TestContext.Current.CancellationToken);
            await store.SaveAsync(job with { JobName = "updated" }, TestContext.Current.CancellationToken);
            Assert.Equal("updated", Assert.Single(await store.QueryAsync(new() { Repository = "o/r" }, TestContext.Current.CancellationToken)).JobName);
            Assert.Equal(3.34m, (await store.SummarizeAsync(new(), TestContext.Current.CancellationToken)).LinuxEquivalentMinutesSaved);
            Assert.Equal(1, await store.PruneAsync(start.AddMinutes(1), TestContext.Current.CancellationToken));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Summaries_limit_newest_matching_runs_and_all_runs_remain_available()
    {
        string root = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        try
        {
            using var store = new SqliteRunHistoryStore(new AppPaths(root));
            DateTimeOffset start = DateTimeOffset.UtcNow;
            for (int index = 0; index < 4; index++)
            {
                await store.SaveAsync(new() { Id = Guid.NewGuid(), RunnerId = "r", JobName = "j", StartedAt = start.AddMinutes(index),
                    CompletedAt = start.AddMinutes(index + 1), Result = index == 3 ? JobResult.Failed : JobResult.Succeeded,
                    Repository = index < 2 ? "octo/old" : "octo/new", Saved = new(1, index + 1) }, TestContext.Current.CancellationToken);
            }
            var latest = await store.SummarizeAsync(new() { Limit = 2 }, TestContext.Current.CancellationToken);
            Assert.Equal(2, latest.TotalRuns);
            Assert.Equal(1, latest.Succeeded);
            Assert.Equal(1, latest.Failed);
            Assert.Equal(7m, latest.LinuxEquivalentMinutesSaved);
            Assert.Equal("octo/new", Assert.Single(latest.Repositories).Repository);
            Assert.Equal(1, (await store.SummarizeAsync(new() { Limit = 1, Repository = "octo/old" }, TestContext.Current.CancellationToken)).TotalRuns);
            Assert.Equal(0, (await store.SummarizeAsync(new() { Limit = 0 }, TestContext.Current.CancellationToken)).TotalRuns);
            var all = await store.SummarizeAsync(new() { Limit = int.MaxValue }, TestContext.Current.CancellationToken);
            Assert.Equal(4, all.TotalRuns);
            Assert.Equal(3, all.Succeeded);
            Assert.Equal(10m, all.LinuxEquivalentMinutesSaved);
            Assert.Equal(2, all.Repositories.Count);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }
}
