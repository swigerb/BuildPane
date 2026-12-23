using System.Globalization;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using BuildPane.Cli.Dashboard;
using BuildPane.Core.Abstractions;
using BuildPane.Core.Models;
using Microsoft.Extensions.Time.Testing;
using Spectre.Console.Rendering;
using Spectre.Console.Testing;

namespace BuildPane.Tests.Cli;

public sealed class DashboardTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 23, 20, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(80, 24)]
    [InlineData(160, 45)]
    [InlineData(100, 30)]
    [InlineData(60, 20)]
    public void Frames_fit_the_terminal_and_escape_external_text(int width, int height)
    {
        foreach (string scenario in new[] { "idle", "building", "failed", "multi", "long", "history", "help" })
        {
            DashboardSnapshot snapshot = Snapshot(scenario);
            var view = new DashboardViewState { Mode = DashboardMode.Attached };
            view.Logs.Add(new LogEntry(1, Now, "first", LogSource.Stdout, LogSeverity.Warning, "warning [bold]not markup[/] \u001b[31mred\u001b[0m"));
            if (scenario == "history")
            {
                view.ToggleHistory();
            }
            if (scenario == "help")
            {
                view.ToggleHelp();
            }
            if (scenario == "multi")
            {
                view.CycleRunner(snapshot);
            }
            if (scenario == "failed")
            {
                view.TogglePause();
                view.ToggleFilter();
            }

            string output = Frame(snapshot, view, width, height);
            WriteFrame(width, height, scenario, output);
            string[] lines = output.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            Assert.Equal(height, lines.Length);
            Assert.All(lines, line => Assert.True(new Segment(line.TrimEnd('\r')).CellCount() <= width, $"Width exceeded: {line}"));
            Assert.Contains("BuildPane", output);
            Assert.Contains("[Q]", output);
            Assert.Contains("[?]", output);
            Assert.DoesNotContain("~", lines[^1]);
            Assert.DoesNotContain("\u001b", output);
            Assert.DoesNotContain("[31m", output);
            if (scenario is "idle" or "building" or "failed" or "multi" or "long")
            {
                Assert.Contains("warning [bold]not markup[/] red", output);
            }
            if (scenario == "history")
            {
                Assert.Contains("History & Stats", output);
            }
            if (scenario == "help")
            {
                Assert.Contains("Keyboard shortcuts", output);
            }
            if (width < 100)
            {
                Assert.DoesNotContain("Fleet / Host / Recent Runs", output);
            }
            else if (scenario != "help" && scenario != "history")
            {
                Assert.Contains("Fleet / Host / Recent Runs", output);
            }
            if (width >= 80 && scenario is "building" or "long")
            {
                Assert.Contains("Checkout", output);
            }
            if (width == 60 && scenario == "building")
            {
                Assert.Contains("Actor: octocat", output);
            }
            if (scenario == "failed")
            {
                Assert.Contains("[PAUSED]", output);
                Assert.Contains("WARN/ERR", output);
            }
        }
    }

    [Fact]
    public void Rendering_is_pure_and_uses_the_supplied_clock()
    {
        DashboardSnapshot snapshot = Snapshot("building");
        var view = new DashboardViewState();
        string first = Frame(snapshot, view, 80, 24);
        string second = Frame(snapshot, view, 80, 24);
        Assert.Equal(first, second);
        Assert.Contains("01:00", first);
        string later = Frame(snapshot, view, 80, 24, Now.AddMinutes(1));
        Assert.Contains("02:00", later);
    }

    [Fact]
    public void Hotkeys_cycle_focus_filter_pause_overlays_and_restart_only_when_idle()
    {
        DashboardSnapshot snapshot = Snapshot("multi");
        var keys = new FakeKeys('n', 'p', 'f', 'h', '?', 'r');
        var controller = new HotkeyController(keys);
        var view = new DashboardViewState();
        Assert.Equal("first", view.FocusedRunner(snapshot)?.RunnerId);
        DashboardCommand restart = Assert.Single(controller.Poll(snapshot, view));
        Assert.Equal("second", restart.RunnerId);
        Assert.Equal("second", view.FocusedRunner(snapshot)?.RunnerId);
        Assert.True(view.Paused);
        Assert.True(view.WarningsOnly);
        Assert.True(view.HistoryOpen);
        Assert.True(view.HelpOpen);
        Assert.Contains("Restart requested", view.Notice);

        snapshot = Snapshot("building");
        view = new DashboardViewState();
        Assert.Empty(new HotkeyController(new FakeKeys('r')).Poll(snapshot, view));
        Assert.Contains("idle", view.Notice);

        snapshot = Snapshot("idle");
        var idleKeys = new FakeKeys('r', 'q');
        controller = new HotkeyController(idleKeys);
        DashboardCommand command = Assert.Single(controller.Poll(snapshot, view));
        Assert.Equal(DashboardCommandKind.RestartRunner, command.Kind);
        Assert.Equal("first", command.RunnerId);
        Assert.True(controller.QuitRequested);
    }

    [Fact]
    public void Log_buffer_freezes_filters_and_drops_oldest_without_mutating_frames()
    {
        var buffer = new LogBuffer(3);
        buffer.Add(new LogEntry(1, Now, null, LogSource.Stdout, LogSeverity.Info, "old"));
        buffer.Add(new LogEntry(2, Now, null, LogSource.Stdout, LogSeverity.Warning, "warning"));
        buffer.SetPaused(true);
        buffer.Add(new LogEntry(3, Now, null, LogSource.Stdout, LogSeverity.Error, "error"));
        buffer.Add(new LogEntry(4, Now, null, LogSource.Stdout, LogSeverity.Info, "new"));
        buffer.Add(new LogEntry(4, Now, null, LogSource.Stdout, LogSeverity.Info, "duplicate"));
        Assert.Equal(2, buffer.Visible().Count);
        buffer.SetWarningsOnly(true);
        Assert.Equal("warning", Assert.Single(buffer.Visible()).Text);
        buffer.SetPaused(false);
        Assert.Equal(["warning", "error"], buffer.Visible().Select(entry => entry.Text));
        buffer.SetWarningsOnly(false);
        Assert.Equal(["warning", "error", "new"], buffer.Visible().Select(entry => entry.Text));
    }

    [Fact]
    public async Task Dashboard_quits_attached_without_sending_shutdown_and_streams_plain_text()
    {
        var source = new FakeSource(DashboardMode.Attached);
        var console = new TestConsole().Width(80).Height(24);
        var keys = new FakeKeys('q');
        Assert.Null(await new DashboardApp(console, source, keys, TimeProvider.System).RunAsync(TestContext.Current.CancellationToken));
        Assert.Empty(source.Commands);

        using var writer = new StringWriter(CultureInfo.InvariantCulture);
        source = new FakeSource(DashboardMode.Local);
        source.Add(new LogEntry(1, Now, null, LogSource.Stdout, LogSeverity.Warning, "\u001b[31mhello\u001b[0m [red]"));
        source.Complete("done");
        Assert.Equal("done", await new PlainTextStreamer(writer, source, false).RunAsync(TestContext.Current.CancellationToken));
        Assert.Contains("[Warning] hello [red]", writer.ToString());
        Assert.DoesNotContain("\u001b", writer.ToString());

        using var json = new StringWriter(CultureInfo.InvariantCulture);
        source = new FakeSource(DashboardMode.Local);
        source.Add(new LogEntry(1, Now, null, LogSource.Stdout, LogSeverity.Error, "error"));
        source.Complete(null);
        await new PlainTextStreamer(json, source, true).RunAsync(TestContext.Current.CancellationToken);
        Assert.Contains("\"severity\":\"Error\"", json.ToString());
    }

    [Fact]
    public async Task Dashboard_polls_keys_on_the_injected_timer()
    {
        var source = new FakeSource(DashboardMode.Attached);
        var console = new TestConsole().Width(80).Height(24);
        var keys = new FakeKeys();
        var time = new FakeTimeProvider(Now);
        Task<string?> running = new DashboardApp(console, source, keys, time).RunAsync(TestContext.Current.CancellationToken);
        Assert.False(running.IsCompleted);
        keys.Add('q');
        time.Advance(TimeSpan.FromMilliseconds(199));
        Assert.False(running.IsCompleted);
        time.Advance(TimeSpan.FromMilliseconds(1));
        Assert.Null(await running);
        Assert.Empty(source.Commands);
    }

    private static string Frame(DashboardSnapshot snapshot, DashboardViewState view, int width, int height, DateTimeOffset? now = null)
    {
        var console = new TestConsole().Width(width).Height(height).SupportsUnicode(true);
        console.Write(DashboardView.Render(snapshot, view, width, height, now ?? Now));
        return console.Output.Replace("\r\n", "\n", StringComparison.Ordinal);
    }

    private static DashboardSnapshot Snapshot(string scenario)
    {
        var job = new JobExecution
        {
            Id = Guid.Parse("11111111-1111-1111-1111-111111111111"), RunnerId = "first", JobName = "build [red]safe[/]",
            Repository = "octo/api", Workflow = "CI", Branch = "feature/[green]safe[/]", CommitSha = "abcdef12345678",
            Actor = "octocat", StartedAt = Now.AddMinutes(-1),
            Steps = [
                new JobStep(1, "Checkout", StepStatus.Succeeded, Now.AddSeconds(-50), Now.AddSeconds(-45)),
                new JobStep(2, "Run tests", StepStatus.Running, Now.AddSeconds(-30)),
                new JobStep(3, "Cleanup", StepStatus.Skipped, Now.AddSeconds(-20), Now.AddSeconds(-20)),
            ],
        };
        var runner = new RunnerState
        {
            RunnerId = "first", Name = "first", Target = "octo/api", Status = RunnerStatus.Listening, ChangedAt = Now,
            Labels = ["self-hosted", "linux"],
        };
        if (scenario is "building" or "long" or "multi")
        {
            runner = runner with { Status = RunnerStatus.Busy, CurrentJob = job };
        }
        if (scenario == "failed")
        {
            runner = runner with { Status = RunnerStatus.Faulted, Message = "failure [red]safe[/]" };
        }
        if (scenario == "long")
        {
            runner = runner with { CurrentJob = job with { JobName = new string('x', 300), Branch = new string('y', 250) } };
        }
        var second = runner with { RunnerId = "second", Name = "second", Status = RunnerStatus.Listening, CurrentJob = null };
        var recent = job with { StartedAt = Now.AddMinutes(-11), CompletedAt = Now.AddMinutes(-10), Result = JobResult.Failed };
        return new DashboardSnapshot
        {
            CapturedAt = Now, StartedAt = Now.AddHours(-2), Version = "1.2.3", ProcessId = 42,
            Runners = scenario is "multi" or "history" ? [runner, second] : [runner],
            RecentRuns = [recent],
            Host = new HostMetricsSnapshot
            {
                SampledAt = Now, CpuPercent = 91, MemoryUsedBytes = 75, MemoryTotalBytes = 100,
                Disks = [new DiskMetrics("_work", 8, 100, true)],
            },
            Totals = new RunHistorySummary { TotalRuns = 10, Succeeded = 8, Failed = 2, LinuxEquivalentMinutesSaved = 123.45m },
        };
    }

    private static void WriteFrame(int width, int height, string scenario, string output)
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "BuildPane.slnx")))
        {
            root = root.Parent;
        }
        if (root is not null)
        {
            string directory = Path.Combine(root.FullName, "artifacts", "ui-frames");
            Directory.CreateDirectory(directory);
            File.WriteAllText(Path.Combine(directory, $"{width}x{height}-{scenario}.txt"), output);
        }
    }

    private sealed class FakeKeys(params char[] keys) : IKeyReader
    {
        private readonly Queue<char> queue = new(keys);
        public void Add(char key) => queue.Enqueue(key);
        public bool TryReadKey(out ConsoleKeyInfo key)
        {
            key = queue.Count == 0 ? default : new ConsoleKeyInfo(queue.Dequeue(), (ConsoleKey)0, false, false, false);
            return key.KeyChar != '\0';
        }
    }

    private sealed class FakeSource(DashboardMode mode) : IDashboardSource
    {
        private readonly Channel<LogEntry> logs = Channel.CreateUnbounded<LogEntry>();
        private readonly TaskCompletionSource<string?> completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public List<DashboardCommand> Commands { get; } = [];
        public DashboardMode Mode => mode;
        public DashboardSnapshot Current => Snapshot("idle");
        public Task<string?> Completion => completion.Task;
        public void Add(LogEntry entry) => logs.Writer.TryWrite(entry);
        public void Complete(string? reason)
        {
            logs.Writer.TryComplete();
            completion.TrySetResult(reason);
        }
        public async IAsyncEnumerable<LogEntry> ReadLogsAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await foreach (LogEntry entry in logs.Reader.ReadAllAsync(cancellationToken))
            {
                yield return entry;
            }
        }
        public Task<DashboardCommandResult> SendAsync(DashboardCommand command, CancellationToken cancellationToken = default)
        {
            Commands.Add(command);
            return Task.FromResult(new DashboardCommandResult(true));
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
