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

    [Fact]
    public async Task Job_page_timestamps_are_parsed_once_and_the_first_bom_is_removed()
    {
        string root = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        try
        {
            string diag = Path.Combine(root, "_diag"), pages = Path.Combine(diag, "pages");
            Directory.CreateDirectory(pages);
            Guid id = Guid.NewGuid();
            File.WriteAllText(Path.Combine(diag, "Worker_1.log"), $"\uFEFFJob ID: {id}\n");
            File.WriteAllText(Path.Combine(pages, $"timeline_{id:D}_1.log"),
                "\uFEFF2026-12-24T04:00:39.1956615Z text\n2026-12-24T04:00:40.125Z ##[warning] caution\nplain text\nembedded 2026-12-24T04:00:41Z stays\n2026-12-24T04:00:42Z     indented: yaml\n2026-12-24T04:00:43Z \tindented: tab\n2026-12-24T04:00:44Z \n");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            var tailer = new DiagnosticsTailer(new DiagnosticsParser(), TimeProvider.System);
            await using var entries = tailer.TailAsync(root, DateTimeOffset.UtcNow.AddMinutes(-1), timeout.Token).GetAsyncEnumerator(TestContext.Current.CancellationToken);
            Assert.True(await entries.MoveNextAsync());
            Assert.Equal(id, Assert.IsType<WorkerJobIdSignal>(entries.Current).JobId);
            Assert.True(await entries.MoveNextAsync());
            var first = Assert.IsType<StepOutputSignal>(entries.Current);
            Assert.Equal(new DateTimeOffset(2026, 12, 24, 4, 0, 39, TimeSpan.Zero).AddTicks(1_956_615), first.Timestamp);
            Assert.Equal("text", first.Text);
            Assert.True(await entries.MoveNextAsync());
            var warning = Assert.IsType<StepOutputSignal>(entries.Current);
            Assert.Equal(LogSeverity.Warning, warning.Severity);
            Assert.Equal("##[warning] caution", warning.Text);
            Assert.True(await entries.MoveNextAsync());
            var plain = Assert.IsType<StepOutputSignal>(entries.Current);
            Assert.Null(plain.Timestamp);
            Assert.Equal("plain text", plain.Text);
            Assert.True(await entries.MoveNextAsync());
            var embedded = Assert.IsType<StepOutputSignal>(entries.Current);
            Assert.Null(embedded.Timestamp);
            Assert.Equal("embedded 2026-12-24T04:00:41Z stays", embedded.Text);
            Assert.True(await entries.MoveNextAsync());
            var indented = Assert.IsType<StepOutputSignal>(entries.Current);
            Assert.Equal("    indented: yaml", indented.Text);
            Assert.True(await entries.MoveNextAsync());
            Assert.Equal("\tindented: tab", Assert.IsType<StepOutputSignal>(entries.Current).Text);
            Assert.True(await entries.MoveNextAsync());
            var blank = Assert.IsType<StepOutputSignal>(entries.Current);
            Assert.Equal("", blank.Text);
            Assert.Equal(new DateTimeOffset(2026, 12, 24, 4, 0, 44, TimeSpan.Zero), blank.Timestamp);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }
}
