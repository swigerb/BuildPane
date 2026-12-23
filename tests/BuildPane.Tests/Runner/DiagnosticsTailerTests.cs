using BuildPane.Core.Models;
using BuildPane.Runner.Diagnostics;

namespace BuildPane.Tests.Runner;

public sealed class DiagnosticsTailerTests
{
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
