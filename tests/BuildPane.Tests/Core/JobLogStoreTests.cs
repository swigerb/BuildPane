using BuildPane.Core.Abstractions;
using BuildPane.Core.Configuration;
using BuildPane.Core.History;
using BuildPane.Core.Logging;
using BuildPane.Core.Models;
using BuildPane.Core.Redaction;
using Microsoft.Extensions.Time.Testing;

namespace BuildPane.Tests.Core;

public sealed class JobLogStoreTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 29, 12, 0, 0, TimeSpan.Zero);
    private readonly string root = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
    private readonly FakeTimeProvider time = new(Now);
    private readonly AppPaths paths;
    private readonly JsonConfigStore config;
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public JobLogStoreTests()
    {
        paths = new(root);
        paths.EnsureCreated();
        config = new(paths);
    }

    public void Dispose() => Directory.Delete(root, true);

    private JobLogStore Store(long max = JobLogStore.MaxLogBytes) => new(paths, config, new LogHub(new SecretRedactor(), time), time, max);
    private Task<BuildPaneConfig> SetAsync(JobLogSettings settings, int retention = 365) =>
        config.UpdateAsync(value => value with { Settings = value.Settings with { JobLogs = settings, HistoryRetentionDays = retention } }, Token);
    private static JobExecution Job(DateTimeOffset started) => new() { Id = Guid.NewGuid(), RunnerId = "r", JobName = "build", StartedAt = started };

    private static async Task WriteAsync(JobLogStore store, JobExecution job, int bytes = 10)
    {
        using IJobLogWriter? writer = await store.CreateAsync(job, Token);
        for (int left = bytes; left > 0; left -= 10_000) writer!.Write(job.StartedAt, new string('x', Math.Min(left, 10_000)));
    }

    [Fact]
    public async Task Lines_can_be_read_as_soon_as_they_are_written_and_only_by_the_user()
    {
        JobLogStore store = Store();
        JobExecution job = Job(Now.AddTicks(1234567));
        Assert.Null(await store.ReadAsync(job, Token));
        using IJobLogWriter? writer = await store.CreateAsync(job, Token);
        writer!.Write(Now.AddMilliseconds(5), "first \u00e9\u6f22");
        writer.Write(Now.AddSeconds(1), "2026-12-29T00:00:00.000Z looks like a time");
        Assert.Equal([new(1, Now.AddMilliseconds(5), "first \u00e9\u6f22"), new(2, Now.AddSeconds(1), "2026-12-29T00:00:00.000Z looks like a time")], (await store.ReadAsync(job, Token))!);
        Assert.True(new JobLogLine(1, null, "An Error").Matches("error"));
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(store.PathOf(job)));
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(Path.GetDirectoryName(store.PathOf(job))!));
        }
    }

    [Fact]
    public async Task A_very_long_log_keeps_its_start_and_its_end()
    {
        JobLogStore store = Store(100_000);
        JobExecution job = Job(Now);
        const int Count = 20_000;
        using (IJobLogWriter? writer = await store.CreateAsync(job, Token))
            for (int line = 1; line <= Count; line++) writer!.Write(Now, "line " + line);
        Assert.InRange(new FileInfo(store.PathOf(job)).Length, 50_000, 100_100);
        IReadOnlyList<JobLogLine> lines = (await store.ReadAsync(job, Token))!;
        Assert.Equal("line 1", lines[0].Text);
        Assert.Equal("line " + Count, lines[^1].Text);
        JobLogLine note = Assert.Single(lines, line => line.Time is null);
        Assert.Contains("left out", note.Text, StringComparison.Ordinal);
        // Whole lines, in order, on both sides of the note.
        int before = int.Parse(lines[note.Number - 2].Text[5..], System.Globalization.CultureInfo.InvariantCulture), after = int.Parse(lines[note.Number].Text[5..], System.Globalization.CultureInfo.InvariantCulture);
        Assert.Equal(before, note.Number - 1);
        Assert.Equal(Count - after + 1, lines.Count - note.Number);
        Assert.Contains($" {after - before - 1} lines", note.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_oldest_logs_go_first_and_none_outlives_its_history()
    {
        JobLogStore store = Store();
        JobExecution[] jobs = [.. Enumerable.Range(0, 4).Select(day => Job(Now.AddDays(-10 * day)))];
        foreach (JobExecution job in jobs) await WriteAsync(store, job, 400_000);
        async Task<int> KeptAsync()
        {
            await store.PruneAsync(Token);
            int kept = 0;
            foreach (JobExecution job in jobs) if (await store.ReadAsync(job, Token) is not null) { Assert.Same(jobs[kept], job); kept++; }
            return kept;
        }
        await SetAsync(new() { Days = 0 });
        Assert.Equal(4, await KeptAsync());
        await SetAsync(new() { Days = 25 });
        Assert.Equal(3, await KeptAsync());
        await SetAsync(new(), retention: 15);
        Assert.Equal(2, await KeptAsync());
        await WriteAsync(store, jobs[2], 400_000);
        await SetAsync(new() { Megabytes = 1 });
        // About 0.4 MB each.
        Assert.Equal(2, await KeptAsync());

        string other = Path.Combine(Path.GetDirectoryName(store.PathOf(jobs[0]))!, "notes.log");
        File.WriteAllText(other, "mine");
        using IJobLogWriter? open = await store.CreateAsync(Job(Now.AddYears(-3)), Token);
        await SetAsync(new() { Megabytes = 0 });
        Assert.Equal(0, await KeptAsync());
        Assert.True(File.Exists(other));
        open!.Write(Now, "still written");
        Assert.Null(await store.CreateAsync(Job(Now), Token));
    }

    [Fact]
    public async Task Open_logs_count_and_go_too_once_nothing_is_written_to_them()
    {
        JobLogStore store = Store();
        JobExecution old = Job(Now.AddDays(-1)), latest = Job(Now);
        await WriteAsync(store, old, 400_000);
        using IJobLogWriter? open = await store.CreateAsync(latest, Token);
        for (int line = 0; line < 80; line++) open!.Write(Now, new string('x', 10_000));
        await SetAsync(new() { Megabytes = 1 });
        await store.PruneAsync(Token);
        Assert.Null(await store.ReadAsync(old, Token));
        Assert.Equal(80, (await store.ReadAsync(latest, Token))!.Count);

        time.Advance(TimeSpan.FromHours(2));
        await store.PruneAsync(Token);
        open!.Write(Now, "late");
        Assert.Equal(81, (await store.ReadAsync(latest, Token))!.Count);
        time.Advance(TimeSpan.FromHours(2));
        await SetAsync(new() { Megabytes = 0 });
        await store.PruneAsync(Token);
        Assert.Null(await store.ReadAsync(latest, Token));
    }

    [Fact]
    public async Task Jobs_that_start_together_all_get_a_log()
    {
        JobLogStore store = Store();
        await SetAsync(new() { Days = 1 });
        await WriteAsync(store, Job(Now));
        for (int round = 0; round < 30; round++)
        {
            for (int index = 0; index < 20; index++) File.WriteAllText(store.PathOf(Job(Now.AddDays(-5))), "old");
            IJobLogWriter?[] writers = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(() => store.CreateAsync(Job(Now), Token), Token)));
            Assert.All(writers, Assert.NotNull);
            foreach (IJobLogWriter? writer in writers) writer!.Dispose();
        }
    }

    [Fact]
    public async Task A_log_that_cannot_be_written_is_reported_once_and_does_not_throw()
    {
        File.WriteAllText(Path.Combine(paths.LogsDirectory, "jobs"), "in the way");
        var log = new LogHub(new SecretRedactor(), time);
        var store = new JobLogStore(paths, config, log, time);
        Assert.Null(await store.CreateAsync(Job(Now), Token));
        Assert.Null(await store.CreateAsync(Job(Now), Token));
        List<LogEntry> entries = [];
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        stop.CancelAfter(TimeSpan.FromMilliseconds(300));
        try { await foreach (LogEntry entry in log.SubscribeAsync(stop.Token)) entries.Add(entry); }
        catch (OperationCanceledException) { }
        Assert.Contains("could not be written", Assert.Single(entries).Text, StringComparison.Ordinal);
    }
}
