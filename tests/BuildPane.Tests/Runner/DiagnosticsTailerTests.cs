using BuildPane.Core.Models;
using BuildPane.Runner.Diagnostics;

namespace BuildPane.Tests.Runner;

public sealed class DiagnosticsTailerTests
{
    [Fact]
    public async Task Back_to_back_jobs_use_newest_unused_worker_log()
    {
        string root = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        try
        {
            string diag = Path.Combine(root, "_diag");
            Directory.CreateDirectory(diag);
            string old = Path.Combine(diag, "Worker_1.log"), next = Path.Combine(diag, "Worker_2.log");
            var time = DateTimeOffset.UtcNow.AddMinutes(-1);
            File.WriteAllText(old, "Job ID: 11111111-1111-1111-1111-111111111111\n");
            File.WriteAllText(next, "Job ID: 22222222-2222-2222-2222-222222222222\n");
            File.SetLastWriteTimeUtc(old, time.AddSeconds(1).UtcDateTime);
            File.SetLastWriteTimeUtc(next, time.AddSeconds(2).UtcDateTime);
            var tailer = new DiagnosticsTailer(new DiagnosticsParser(), TimeProvider.System);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            await using (var entries = tailer.TailAsync(root, time, timeout.Token).GetAsyncEnumerator(timeout.Token))
            {
                Assert.True(await entries.MoveNextAsync());
                Assert.Equal(Guid.Parse("22222222-2222-2222-2222-222222222222"), Assert.IsType<WorkerJobIdSignal>(entries.Current).JobId);
            }
            await using var second = tailer.TailAsync(root, time.AddSeconds(2), timeout.Token).GetAsyncEnumerator(timeout.Token);
            Assert.True(await second.MoveNextAsync());
            Assert.Equal(Guid.Parse("11111111-1111-1111-1111-111111111111"), Assert.IsType<WorkerJobIdSignal>(second.Current).JobId);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Follows_worker_and_page_files_without_repeating_lines()
    {
        string root = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        try
        {
            string diag = Path.Combine(root, "_diag"), pages = Path.Combine(diag, "pages");
            Directory.CreateDirectory(pages);
            Guid id = Guid.NewGuid();
            File.WriteAllText(Path.Combine(diag, "Worker_1.log"), $"Job ID: {id}\n");
            File.WriteAllText(Path.Combine(pages, $"timeline_{id:D}_1.log"), "##[warning] caution\n");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            var tailer = new DiagnosticsTailer(new DiagnosticsParser(), TimeProvider.System);
            await using var entries = tailer.TailAsync(root, DateTimeOffset.UtcNow.AddMinutes(-1), timeout.Token).GetAsyncEnumerator(TestContext.Current.CancellationToken);
            Assert.True(await entries.MoveNextAsync());
            Assert.Equal(id, Assert.IsType<WorkerJobIdSignal>(entries.Current).JobId);
            Assert.True(await entries.MoveNextAsync());
            Assert.Equal(LogSeverity.Warning, Assert.IsType<StepOutputSignal>(entries.Current).Severity);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }
}
