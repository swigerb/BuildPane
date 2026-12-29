using BuildPane.Core.Logging;
using BuildPane.Core.Models;
using BuildPane.Core.Redaction;

namespace BuildPane.Tests.Core;

public sealed class LogHubTests
{
    [Fact]
    public async Task Publishes_blank_job_lines()
    {
        var hub = new LogHub(new SecretRedactor(), TimeProvider.System);
        hub.Publish("r", LogSource.Step, LogSeverity.Info, "");
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cancellation.CancelAfter(TimeSpan.FromSeconds(5));
        await using var entries = hub.SubscribeAsync(cancellation.Token).GetAsyncEnumerator(cancellation.Token);
        Assert.True(await entries.MoveNextAsync());
        Assert.Equal("", entries.Current.Text);
        Assert.Equal(LogSource.Step, entries.Current.Source);
    }

    [Fact]
    public void Job_output_does_not_push_out_own_messages()
    {
        string root = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        try
        {
            string own = Path.Combine(root, "daemon.log"), jobs = Path.Combine(root, "jobs.log");
            var hub = new LogHub(new SecretRedactor(), TimeProvider.System, logPath: own, jobLogPath: jobs, maxLogBytes: 500);
            hub.Publish(null, LogSource.BuildPane, LogSeverity.Error, "own message");
            hub.Publish("r", LogSource.Stdout, LogSeverity.Info, "listener message");
            for (int line = 0; line < 100; line++) hub.Publish("r", LogSource.Step, LogSeverity.Info, "job output");
            string text = File.ReadAllText(own);
            Assert.Contains("own message", text, StringComparison.Ordinal);
            Assert.Contains("listener message", text, StringComparison.Ordinal);
            Assert.DoesNotContain("job output", text, StringComparison.Ordinal);
            Assert.Contains("job output", File.ReadAllText(jobs), StringComparison.Ordinal);
            Assert.True(File.Exists(jobs + ".1"));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Removes_complete_ansi_sequences_and_controls_before_redacting()
    {
        string token = "ghp_" + "1234567890abcdef";
        var redactor = new SecretRedactor();
        redactor.AddSecret("my-known-secret");
        var hub = new LogHub(redactor, TimeProvider.System);
        hub.Publish("r", LogSource.Stdout, LogSeverity.Info, $"\u001b[31m{token}\u001b[0m\n\u009b32mpassed\u009b0m\nmy-known\0-secret\n\u001b]0;hidden-title\u0007visible");
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cancellation.CancelAfter(TimeSpan.FromSeconds(5));
        await using var entries = hub.SubscribeAsync(cancellation.Token).GetAsyncEnumerator(TestContext.Current.CancellationToken);
        string[] expected = ["***", "passed", "***", "visible"];
        foreach (string value in expected)
        {
            Assert.True(await entries.MoveNextAsync());
            Assert.Equal(value, entries.Current.Text);
        }
    }

    [Fact]
    public async Task Registers_multiline_masks_before_splitting_output()
    {
        var hub = new LogHub(new SecretRedactor(), TimeProvider.System);
        hub.Publish(null, LogSource.Stdout, LogSeverity.Info, "::add-mask::first-line%0Asecond-line\nfirst-line\nsecond-line");
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cancellation.CancelAfter(TimeSpan.FromSeconds(5));
        await using var entries = hub.SubscribeAsync(cancellation.Token).GetAsyncEnumerator(cancellation.Token);
        string[] expected = ["::add-mask::***", "***", "***"];
        foreach (string value in expected)
        {
            Assert.True(await entries.MoveNextAsync());
            Assert.Equal(value, entries.Current.Text);
        }
    }

    [Fact]
    public async Task Publishes_redacted_lines_with_sequences_and_capacity()
    {
        var hub = new LogHub(new SecretRedactor(), TimeProvider.System, 2);
        hub.Publish("r", LogSource.Stdout, LogSeverity.Info, "first\npassword=hidden\nthird");
        using var cancellation = new CancellationTokenSource();
        await using var entries = hub.SubscribeAsync(cancellation.Token).GetAsyncEnumerator(TestContext.Current.CancellationToken);
        Assert.True(await entries.MoveNextAsync());
        Assert.Equal(2, entries.Current.Sequence);
        Assert.DoesNotContain("hidden", entries.Current.Text);
        Assert.True(await entries.MoveNextAsync());
        Assert.Equal("third", entries.Current.Text);
    }

    [Fact]
    public void Disk_log_includes_runner_id_and_reports_a_write_failure_only_once()
    {
        string root = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            string path = Path.Combine(root, "daemon.log");
            var hub = new LogHub(new SecretRedactor(), TimeProvider.System, logPath: path);
            hub.Publish("first", LogSource.Stdout, LogSeverity.Info, "one");
            hub.Publish("second", LogSource.Stdout, LogSeverity.Info, "two");
            string[] lines = File.ReadAllLines(path);
            Assert.Contains("[first] [Info] one", lines[0]);
            Assert.Contains("[second] [Info] two", lines[1]);
            File.Delete(path);
            Directory.CreateDirectory(path);
            var output = new StringWriter();
            TextWriter original = Console.Error;
            try
            {
                Console.SetError(output);
                hub.Publish("first", LogSource.Stdout, LogSeverity.Info, "failed");
                hub.Publish("first", LogSource.Stdout, LogSeverity.Info, "failed again");
            }
            finally { Console.SetError(original); }
            Assert.Single(output.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries));
            Assert.Contains("Could not write the daemon log", output.ToString());
        }
        finally { Directory.Delete(root, true); }
    }
}
