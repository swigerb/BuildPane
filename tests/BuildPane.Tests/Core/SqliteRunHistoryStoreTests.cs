using BuildPane.Core.Configuration;
using BuildPane.Core.History;
using BuildPane.Core.Models;
using Microsoft.Data.Sqlite;

namespace BuildPane.Tests.Core;

public sealed class SqliteRunHistoryStoreTests
{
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
                command.CommandText = "PRAGMA user_version=2";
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
            Assert.Equal(1L, await command.ExecuteScalarAsync(TestContext.Current.CancellationToken));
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
}
