using BuildPane.Core.Configuration;
using BuildPane.Core.History;
using BuildPane.Core.Models;

namespace BuildPane.Tests.Core;

public sealed class SqliteRunHistoryStoreTests
{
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
