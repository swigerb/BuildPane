using BuildPane.Core.History;
using BuildPane.Core.Models;
using BuildPane.Tests.Platform;
using Microsoft.Data.Sqlite;

namespace BuildPane.Tests.Core;

public sealed class StepHistoryTests : IDisposable
{
    private static readonly DateTimeOffset Start = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
    private readonly TestPaths paths = new();
    private readonly SqliteRunHistoryStore store;
    private readonly CancellationToken cancel = TestContext.Current.CancellationToken;

    public StepHistoryTests() => store = new(paths);
    public void Dispose()
    {
        store.Dispose();
        if (Directory.Exists(paths.Root)) Directory.Delete(paths.Root, true);
    }

    [Fact]
    public async Task Steps_are_compared_with_earlier_runs_of_the_same_job()
    {
        await store.SaveAsync(Job(1, ("restore", 10), ("test", 20), ("test", 40)), cancel);
        // A new step moves the numbers; the averages follow the names.
        await store.SaveAsync(Job(2, ("checkout", 1), ("restore", 20), ("test", 20), ("test", 60)), cancel);
        await store.SaveAsync(Job(3, ("test", 500)) with { JobName = "build (windows)" }, cancel);
        await store.SaveAsync(Job(4, ("test", 500)) with { Repository = "o/other" }, cancel);
        await store.SaveAsync(Job(9, ("test", 500)), cancel);
        JobExecution job = Job(5, ("restore", 22), ("test", 31), ("test", 74), ("renamed", 900));
        await store.SaveAsync(job, cancel);

        JobStep[] steps = [.. (await LoadAsync(job.Id)).Steps];
        Assert.Equal([15d, 20, 50, null], steps.Select(step => step.Average?.TotalSeconds));
        // 22 s is less than 1.5 x 15; 31 s is 11 s and half more; 74 s is not half more.
        Assert.Equal([false, true, false, null], steps.Select(step => step.Slower));
        Assert.Equal(["restore", "test", "test", "renamed"], steps.Select(step => step.Name));
    }

    [Fact]
    public async Task Only_successful_steps_and_the_newest_runs_count()
    {
        for (int day = 1; day <= SqliteRunHistoryStore.ComparedRuns + 3; day++)
            await store.SaveAsync(Job(day, ("test", day <= 3 ? 1000 : 10)), cancel);
        JobExecution failed = Job(25, ("test", 700));
        await store.SaveAsync(failed with { Steps = [failed.Steps[0] with { Status = StepStatus.Failed }] }, cancel);
        // Runs from before steps were recorded take no place among the compared ones.
        await store.SaveAsync(Job(26), cancel);
        JobExecution job = Job(27, ("test", 12));
        await store.SaveAsync(job, cancel);
        JobStep step = Assert.Single((await LoadAsync(job.Id)).Steps);
        // The failed run is one of the twenty, so four days of 1-3 fall out.
        Assert.Equal(10, step.Average!.Value.TotalSeconds);
        Assert.False(step.Slower);
    }

    [Fact]
    public async Task Later_saves_replace_steps_and_a_save_without_steps_keeps_them()
    {
        JobExecution job = Job(1, ("a", 1), ("b", 2));
        await store.SaveAsync(job with { Steps = [job.Steps[0], job.Steps[1] with { Status = StepStatus.Running, CompletedAt = null }] }, cancel);
        // The job ended, so the step is not running, whatever the log says.
        Assert.Equal([StepStatus.Succeeded, StepStatus.Unknown], (await LoadAsync(job.Id)).Steps.Select(step => step.Status));
        await store.SaveAsync(job, cancel);
        await store.SaveAsync(job with { Steps = [] }, cancel);
        Assert.Equal(job.Steps.Select(step => (step.Number, step.Name, step.Status, step.StartedAt, step.CompletedAt)),
            (await LoadAsync(job.Id)).Steps.Select(step => (step.Number, step.Name, step.Status, step.StartedAt, step.CompletedAt)));
        Assert.Empty(Assert.Single(await store.QueryAsync(new(), cancel)).Steps);
    }

    [Fact]
    public async Task Canceled_and_abandoned_jobs_keep_what_is_known()
    {
        JobExecution job = Job(1, ("a", 1), ("b", 2), ("c", 3)) with { Result = JobResult.Canceled };
        await store.SaveAsync(job with { Repository = null, Steps = [job.Steps[0], job.Steps[1] with { Status = StepStatus.Canceled }, job.Steps[2] with { Status = StepStatus.Skipped }] }, cancel);
        Assert.Equal([StepStatus.Succeeded, StepStatus.Canceled, StepStatus.Skipped], (await LoadAsync(job.Id)).Steps.Select(step => step.Status));
        Assert.All((await LoadAsync(job.Id)).Steps, step => Assert.Null(step.Average));
        JobExecution open = Job(2, ("a", 1)) with { CompletedAt = null };
        await store.SaveAsync(open with { Steps = [open.Steps[0] with { Status = StepStatus.Running, CompletedAt = null }] }, cancel);
        Assert.Equal(StepStatus.Running, Assert.Single((await LoadAsync(open.Id)).Steps).Status);
    }

    [Fact]
    public async Task Steps_go_with_their_job_and_stay_small()
    {
        for (int day = 1; day <= 20; day++) await store.SaveAsync(Job(day, [.. Enumerable.Range(1, 100).Select(number => ("Run a step with a fairly ordinary name " + number, 5))]), cancel);
        Assert.Equal(2000L, await ScalarAsync("SELECT COUNT(*) FROM steps"));
        // About 100 bytes a step.
        Assert.InRange(await ScalarAsync("SELECT page_count * page_size FROM pragma_page_count, pragma_page_size"), 1, 600_000);
        Assert.Equal(19, await store.PruneAsync(Start.AddDays(19), cancel));
        Assert.Equal(100L, await ScalarAsync("SELECT COUNT(*) FROM steps"));
    }

    [Fact]
    public async Task Version_2_is_upgraded_with_its_runs()
    {
        JobExecution job = Job(1, ("a", 1)) with { LogExcerpt = "kept", FailingStep = "a" };
        await store.SaveAsync(job, cancel);
        await ScalarAsync("DROP TABLE steps; ALTER TABLE runs DROP COLUMN dollars; PRAGMA user_version=2; SELECT 0");
        using var upgraded = new SqliteRunHistoryStore(paths);
        JobExecution read = Assert.Single(await upgraded.QueryAsync(new() { IncludeSteps = true, IncludeExcerpt = true }, cancel));
        Assert.Equal((job.Id, "kept", "a", 0), (read.Id, read.LogExcerpt, read.FailingStep, read.Steps.Count));
        Assert.Equal(4L, await ScalarAsync("PRAGMA user_version"));
        await upgraded.SaveAsync(job, cancel);
        Assert.Single(Assert.Single(await upgraded.QueryAsync(new() { IncludeSteps = true }, cancel)).Steps);
    }

    private async Task<JobExecution> LoadAsync(Guid id) => Assert.Single(await store.QueryAsync(new() { Id = id, IncludeSteps = true }, cancel));

    private async Task<long> ScalarAsync(string sql)
    {
        await using var connection = new SqliteConnection($"Data Source={paths.DatabaseFile};Pooling=False");
        await connection.OpenAsync(cancel);
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = sql;
        return (long)(await command.ExecuteScalarAsync(cancel))!;
    }

    private static JobExecution Job(int day, params (string Name, int Seconds)[] steps)
    {
        DateTimeOffset start = Start.AddDays(day - 1);
        return new()
        {
            Id = Guid.NewGuid(), RunnerId = "r", JobName = "build", StartedAt = start, CompletedAt = start.AddHours(1), Result = JobResult.Succeeded, Repository = "o/r", Workflow = "ci", JobKey = "build", RunId = day,
            Steps = [.. steps.Select((step, index) => new JobStep(index + 1, step.Name, StepStatus.Succeeded, start, start.AddSeconds(step.Seconds)))],
        };
    }
}
