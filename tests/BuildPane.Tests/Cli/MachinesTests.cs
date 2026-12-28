using System.Threading.Channels;
using BuildPane.Cli.Commands;
using BuildPane.Cli.Composition;
using BuildPane.Cli.Dashboard;
using BuildPane.Cli.Dashboard.Panes;
using BuildPane.Cli.Machines;
using BuildPane.Core.Abstractions;
using BuildPane.Core.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Spectre.Console;
using Spectre.Console.Cli;
using Spectre.Console.Cli.Testing;
using Spectre.Console.Rendering;
using Spectre.Console.Testing;

namespace BuildPane.Tests.Cli;

public sealed class MachinesTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 28, 20, 0, 0, TimeSpan.Zero);
    private static readonly MachineProfile Linux = new() { Name = "linux", Wsl = "Ubuntu" };
    private static readonly MachineProfile Vm = new() { Name = "build-vm", Ssh = "me@vm" };
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_slow_machine_holds_up_no_other_and_failures_are_retried_less_and_less()
    {
        var time = new FakeTimeProvider(Now);
        var connector = new Connector();
        var slow = new TaskCompletionSource<MachineConnection>();
        connector.Answers["linux"] = () => slow.Task;
        connector.Answers["build-vm"] = () => Task.FromResult(new MachineConnection(MachineStatus.Unreachable, Message: "Connection refused"));
        var monitor = new MachinesMonitor([Linux, Vm], connector, time);
        using var stop = new CancellationTokenSource();
        Task running = monitor.RunAsync(stop.Token);
        await UntilAsync(() => monitor.Current[1].NextTry is not null);
        Assert.Equal((MachineStatus.Connecting, MachineStatus.Unreachable), (monitor.Current[0].Status, monitor.Current[1].Status));
        Assert.Equal("Connection refused", monitor.Current[1].Message);
        foreach (int seconds in new[] { 5, 10, 20, 40, 80, 160, 300, 300 })
        {
            int calls = connector.Calls("build-vm");
            await UntilAsync(() => monitor.Current[1].NextTry == time.GetUtcNow().AddSeconds(seconds));
            time.Advance(TimeSpan.FromSeconds(seconds));
            await UntilAsync(() => connector.Calls("build-vm") == calls + 1);
        }
        Assert.Equal(1, connector.Calls("linux"));
        await UntilAsync(() => monitor.Current[1].NextTry is not null);
        monitor.Retry("build-vm");
        await UntilAsync(() => connector.Calls("build-vm") == 10);
        slow.SetResult(new(MachineStatus.Connected, new Source(Snapshot("r"))));
        await UntilAsync(() => monitor.Current[0].Status == MachineStatus.Connected);
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
    }

    [Fact]
    public async Task A_lost_connection_keeps_nothing_old_and_starts_again_soon_only_after_a_stable_one()
    {
        var time = new FakeTimeProvider(Now);
        var connector = new Connector();
        Source source = new(Snapshot("r"));
        connector.Answers["linux"] = () => Task.FromResult(new MachineConnection(MachineStatus.Connected, source));
        var monitor = new MachinesMonitor([Linux], connector, time);
        using var stop = new CancellationTokenSource();
        Task running = monitor.RunAsync(stop.Token);
        foreach ((int lasted, int expected) in new[] { (1, 5), (1, 10), (31, 5) })
        {
            await UntilAsync(() => monitor.Current[0].Snapshot is not null);
            Source lost = source;
            source.Snapshot = Snapshot("a", "b");
            Assert.Equal(2, monitor.Current[0].Snapshot!.Runners.Count);
            source.Log(new(1, Now, "a", LogSource.Stdout, LogSeverity.Info, "line"));
            await UntilAsync(() => lost.Unread == 0);
            time.Advance(TimeSpan.FromSeconds(lasted));
            source = new(Snapshot("r"));
            lost.Complete("The daemon stopped.");
            await UntilAsync(() => monitor.Current[0].NextTry is not null);
            MachineState state = monitor.Current[0];
            Assert.Equal((MachineStatus.Unreachable, "The daemon stopped.", time.GetUtcNow(), time.GetUtcNow().AddSeconds(expected)), (state.Status, state.Message, state.LastSeen, state.NextTry));
            Assert.Null(state.Snapshot);
            Assert.True(lost.Disposed);
            time.Advance(TimeSpan.FromSeconds(expected));
        }
        await UntilAsync(() => monitor.Current[0].Snapshot is not null);
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
        Assert.True(source.Disposed);
    }

    [Fact]
    public async Task An_unexpected_error_does_not_end_the_monitor()
    {
        var connector = new Connector();
        connector.Answers["linux"] = () => throw new InvalidOperationException("odd");
        var monitor = new MachinesMonitor([Linux], connector, new FakeTimeProvider(Now));
        using var stop = new CancellationTokenSource();
        Task running = monitor.RunAsync(stop.Token);
        await UntilAsync(() => monitor.Current[0].NextTry is not null);
        Assert.Equal((MachineStatus.Unreachable, "odd"), (monitor.Current[0].Status, monitor.Current[0].Message));
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
    }

    [Fact]
    public void Machines_with_the_same_runner_id_stay_apart_in_the_runners_tab()
    {
        DashboardSnapshot local = Snapshot("runner", "second");
        DashboardViewState view = View(
            new(Linux, MachineStatus.Connected, Snapshot("runner") with { Alerts = [new(JobAlertKind.Stuck, "build", null, "runner", Now, "No output", "buildpane logs runner")] }),
            new(Vm, MachineStatus.Connected, Snapshot("runner") with
            {
                Runners = [Snapshot("runner").Runners[0] with { Status = RunnerStatus.Paused }],
                RunnerSupport = [new("runner", "2.300.0", Now.AddDays(1))],
            }));
        view.SelectTab(DashboardTab.Runners);
        string frame = Frame(local, view, 160, 45);
        Assert.Contains("Runners (4)", frame);
        Assert.Contains("linux/runner", frame);
        Assert.Contains("build-vm/runner", frame);
        Press(view, local, ConsoleKey.DownArrow, 2);
        Assert.Equal("linux/runner", view.FocusedRunnerId);
        frame = Frame(local, view, 160, 45);
        Assert.Contains("Try: buildpane logs runner on linux", frame);
        Assert.Contains("buildpane watch --machine linux", frame);
        Press(view, local, ConsoleKey.DownArrow, 1);
        frame = Frame(local, view, 160, 45);
        Assert.Contains("On build-vm: Run 'buildpane runner update runner' before", frame);
        // The machine goes away while its runner is selected.
        view.Machines.Items = [view.Machines.Items[0], new(Vm, MachineStatus.Unreachable)];
        Frame(local, view, 160, 45);
        Assert.Equal("linux/runner", view.FocusedRunnerId);
        view.SelectTab(DashboardTab.Overview);
        Assert.DoesNotContain("linux/runner", Frame(local, view, 160, 45));
    }

    [Fact]
    public void Runners_of_other_machines_take_no_commands()
    {
        DashboardSnapshot local = Snapshot("runner"), remote = Snapshot("runner");
        var job = new JobExecution { Id = Guid.NewGuid(), RunnerId = "runner", JobName = "build", StartedAt = Now };
        remote = remote with { Runners = [remote.Runners[0] with { Status = RunnerStatus.Busy, CurrentJob = job }] };
        DashboardViewState view = View(new MachineState(Linux, MachineStatus.Connected, remote));
        view.SelectTab(DashboardTab.Runners);
        Press(view, local, ConsoleKey.DownArrow, 1);
        foreach (char key in "rdct")
        {
            view.SetNotice(null);
            Assert.Null(Press(view, local, key));
            Assert.StartsWith("linux is view only", view.Notice);
            Assert.Null(view.CancelRequest);
            Assert.Null(view.Processes.Target);
        }
        Press(view, local, ConsoleKey.Enter, 1);
        Assert.Equal(DashboardTab.Runners, view.Tab);
        Assert.Contains("buildpane watch --machine linux", view.Notice);
        Press(view, local, ConsoleKey.UpArrow, 1);
        Assert.Equal(new(DashboardCommandKind.RestartRunner, "runner"), Press(view, local, 'r'));
        Press(view, local, ConsoleKey.Enter, 1);
        Assert.Equal(DashboardTab.Overview, view.Tab);
    }

    [Fact]
    public async Task A_dashboard_of_another_machine_shows_processes_and_refuses_the_rest()
    {
        DashboardSnapshot snapshot = Snapshot("runner");
        var job = new JobExecution { Id = Guid.NewGuid(), RunnerId = "runner", JobName = "build", StartedAt = Now };
        snapshot = snapshot with { Runners = [snapshot.Runners[0] with { Status = RunnerStatus.Busy, CurrentJob = job }] };
        var view = new DashboardViewState { Mode = DashboardMode.Attached, Machine = "linux" };
        string frame = Frame(snapshot, view, 160, 45);
        Assert.Contains("linux (view only)", frame);
        Assert.DoesNotContain("[R]", frame);
        Assert.DoesNotContain("[D]", frame);
        Assert.DoesNotContain("[C]", frame);
        Assert.Contains("[Q] Detach  [P] Pause  [F] Filter  [H] History  [N] Next  [T] Processes  [?] Help", frame);
        foreach (char key in "rdc")
        {
            Assert.Null(Press(view, snapshot, key));
            Assert.StartsWith("linux is view only", view.Notice);
            Assert.Null(view.CancelRequest);
        }
        Press(view, snapshot, 't');
        Assert.NotNull(view.Processes.Target);
        view.Processes.Update(view.Processes.Target!.Value, new(true) { Processes = [new(new(1, 1), 0, "node", null, 1, 1, Now)] });
        Frame(snapshot, view, 160, 45);
        Press(view, snapshot, 'k');
        Assert.Null(view.Processes.Confirming);

        var source = new Source(snapshot);
        var viewOnly = new ViewOnlySource(source, "linux");
        foreach (DashboardCommandKind kind in Enum.GetValues<DashboardCommandKind>())
            Assert.Equal(kind == DashboardCommandKind.ListProcesses, (await viewOnly.SendAsync(new(kind, "runner"), Token)).Accepted);
        Assert.Equal(DashboardCommandKind.ListProcesses, Assert.Single(source.Commands).Kind);
    }

    [Fact]
    public void The_machines_tab_lists_every_machine_and_explains_the_selected_one()
    {
        DashboardSnapshot local = Snapshot("one");
        DashboardViewState view = View(
            new(Linux, MachineStatus.Connected, Snapshot("a", "b") with { Version = "9.8.7", Host = new() { SampledAt = Now, CpuPercent = 12, MemoryUsedBytes = 45, MemoryTotalBytes = 100 } }),
            new(Vm, MachineStatus.NotInstalled, Message: "BuildPane was not found there.", LastSeen: Now.AddHours(-2), NextTry: Now.AddSeconds(90)),
            new(new() { Name = "old", Wsl = "Debian" }, MachineStatus.Stopped, Message: "WSL is not running this distribution."));
        view.SelectTab(DashboardTab.Machines);
        string frame = Frame(local, view, 120, 40);
        Assert.Contains("[5 Machines !1]", frame);
        Assert.Contains("Machines (4)", frame);
        Assert.Contains(">this computer", frame);
        Assert.Contains("CPU  12%  RAM  45%  2 runners: 2 listening", frame);
        Assert.Contains("✖ Not installed", frame);
        Assert.Contains("○ Not running", frame);

        Press(view, local, ConsoleKey.DownArrow, 1);
        frame = Frame(local, view, 120, 40);
        Assert.Contains("linux  |  WSL Ubuntu  |  BuildPane 9.8.7  |  view only", frame);
        Assert.Contains("● b  Listening", frame);
        foreach (char key in "rdnctxo") Assert.Null(Press(view, local, key));
        Assert.Null(view.Notice);

        Press(view, local, ConsoleKey.DownArrow, 1);
        frame = Frame(local, view, 120, 40);
        Assert.Contains("build-vm  |  SSH me@vm", frame);
        Assert.Contains("Last seen 2h ago. Next try in 01:30.", frame);
        Assert.Contains("Enter try again now", frame);
        var hotkeys = new HotkeyController(new Keys());
        hotkeys.Handle(Key(ConsoleKey.Enter), local, view);
        Assert.Equal(["build-vm"], hotkeys.MachineRetries);

        Press(view, local, ConsoleKey.UpArrow, 1);
        Press(view, local, ConsoleKey.Enter, 1);
        Assert.Equal((DashboardTab.Runners, "linux/a"), (view.Tab, view.FocusedRunnerId));
        view.SelectTab(DashboardTab.Machines);
        Press(view, local, ConsoleKey.PageUp, 1);
        Press(view, local, ConsoleKey.Enter, 1);
        Assert.Equal((DashboardTab.Runners, "one"), (view.Tab, view.FocusedRunnerId));
        view.SelectTab(DashboardTab.Machines);
        Press(view, local, ConsoleKey.Escape, 1);
        Assert.Equal(DashboardTab.Overview, view.Tab);
    }

    [Fact]
    public void Without_machines_the_tab_says_how_to_add_them_or_what_is_wrong()
    {
        var view = new DashboardViewState();
        view.SelectTab(DashboardTab.Machines);
        Assert.Contains("under \"machines\" in config.json", Frame(Snapshot("a"), view, 80, 24));
        view.Machines.Problem = "config.json is not valid: machines";
        string frame = Frame(Snapshot("a"), view, 80, 24);
        Assert.Contains("config.json is not valid", frame);
        Assert.Contains("Machines !1]", frame);
    }

    [Fact]
    public void Every_terminal_size_works_with_many_and_hostile_machines()
    {
        string bad = "[red]x[/]\e[31m" + new string('m', 300);
        DashboardSnapshot remote = Snapshot([.. Enumerable.Range(0, 30).Select(index => new string('長', 30) + index)]);
        MachineState[] machines = [.. Enumerable.Range(0, 20).Select(index => new MachineState(Linux with { Name = new string('n', 31) + index }, (MachineStatus)(index % 8),
            index % 8 == 1 ? remote with { Version = bad } : null, bad, Now, Now.AddMinutes(1)))];
        foreach ((int width, int height) in new[] { (1, 1), (2, 3), (5, 5), (10, 8), (20, 10), (40, 12), (60, 20), (80, 24), (100, 30), (120, 11), (160, 12), (160, 45) })
            foreach (DashboardTab tab in new[] { DashboardTab.Machines, DashboardTab.Runners })
                for (int selected = 0; selected < 21; selected++)
                {
                    DashboardViewState view = View(machines);
                    view.SelectTab(tab);
                    Press(view, Snapshot("a"), ConsoleKey.DownArrow, selected);
                    string[] lines = Frame(Snapshot("a"), view, width, height).Split('\n', StringSplitOptions.RemoveEmptyEntries);
                    Assert.True(lines.Length <= height);
                    Assert.All(lines, line => Assert.True(new Segment(line).CellCount() <= width, $"{width}x{height} {tab}: {line}"));
                    Assert.All(lines, line => Assert.DoesNotContain('\e', line));
                    if (tab == DashboardTab.Machines && width >= 80 && height >= 11) Assert.Contains(lines, line => line.Contains('>'));
                }
    }

    [Fact]
    public async Task The_dashboard_connects_and_closes_the_connections_when_it_ends()
    {
        var connector = new Connector();
        var remote = new Source(Snapshot("far"));
        connector.Answers["linux"] = () => Task.FromResult(new MachineConnection(MachineStatus.Connected, remote));
        var console = new TestConsole().Width(120).Height(30);
        var keys = new Keys('5');
        var app = new DashboardApp(console, new Source(Snapshot("near")), keys, TimeProvider.System, machines: new(new([Linux], connector, TimeProvider.System)));
        Task<string?> running = app.RunAsync(Token);
        await UntilAsync(() => console.Output.Contains("1 runner: 1 listening", StringComparison.Ordinal) && console.Output.Contains("Connected", StringComparison.Ordinal));
        keys.Add('q');
        await running.WaitAsync(TimeSpan.FromSeconds(10), Token);
        Assert.True(remote.Disposed);
    }

    [Fact]
    public async Task Nothing_another_machine_sends_ends_the_dashboard()
    {
        var connector = new Connector();
        DashboardSnapshot odd = Snapshot("far");
        connector.Answers["linux"] = () => Task.FromResult(new MachineConnection(MachineStatus.Connected, new Source(odd with { Runners = [null!] })));
        var console = new TestConsole().Width(120).Height(30);
        var keys = new Keys('5');
        Task<string?> running = new DashboardApp(console, new Source(Snapshot("near")), keys, TimeProvider.System, machines: new(new([Linux], connector, TimeProvider.System))).RunAsync(Token);
        await UntilAsync(() => running.IsCompleted || console.Output.Contains("The other machines are hidden", StringComparison.Ordinal));
        Assert.False(running.IsCompleted);
        keys.Add('q');
        await running.WaitAsync(TimeSpan.FromSeconds(10), Token);

        DashboardViewState view = View(new MachineState(Linux, MachineStatus.Connected, odd with
        {
            Runners = [odd.Runners[0] with { Status = RunnerStatus.Paused }], RunnerSupport = [new("far", "1", DateTimeOffset.MinValue), new("far", "1", DateTimeOffset.MaxValue)],
        }));
        view.SelectTab(DashboardTab.Runners);
        Press(view, Snapshot("near"), ConsoleKey.DownArrow, 1);
        Assert.Contains("since 0001-01-01", Frame(Snapshot("near"), view, 160, 45));
    }

    [Fact]
    public async Task Watch_machine_streams_that_machine_and_explains_failures()
    {
        var connector = new Connector();
        var remote = new Source(Snapshot("far"));
        remote.Log(new(1, Now, "far", LogSource.Stdout, LogSeverity.Info, "hello from there"));
        remote.Complete(null);
        connector.Answers["linux"] = () => Task.FromResult(new MachineConnection(MachineStatus.Connected, remote));
        connector.Answers["build-vm"] = () => Task.FromResult(new MachineConnection(MachineStatus.NoDaemon, Message: "No daemon is running there."));
        var console = new TestConsole();
        var errors = new StringWriter();
        IServiceCollection services = new ServiceCollection().AddBuildPane().AddSingleton<IAnsiConsole>(console)
            .AddSingleton(new CommandOutput(console, errors, new StringReader(""), true)).AddSingleton<IConfigStore>(new Config()).AddSingleton<IMachineConnector>(connector);
        var tester = new CommandAppTester(new TypeRegistrar(services), console: console);
        tester.Configure(config => { CommandConfiguration.Configure(config); config.PropagateExceptions(); });
        Assert.Equal(0, (await tester.RunAsync(["watch", "--machine", "LINUX", "--no-tui"], Token)).ExitCode);
        Assert.Contains("[far] [Info] hello from there", console.Output);
        Assert.True(remote.Disposed);
        Assert.NotEqual(0, (await tester.RunAsync(["watch", "--machine", "build-vm", "--json"], Token)).ExitCode);
        Assert.Contains("\"code\":\"daemon\",\"message\":\"Could not connect to build-vm: No daemon is running there.\"", errors.ToString());
        Assert.NotEqual(0, (await tester.RunAsync(["watch", "--machine", "other", "--json"], Token)).ExitCode);
        Assert.Contains("\"code\":\"not_found\"", errors.ToString());
        Assert.Contains("config.json has: linux, build-vm.", errors.ToString());
    }

    private static DashboardViewState View(params MachineState[] machines)
    {
        var view = new DashboardViewState();
        view.Machines.Items = machines;
        return view;
    }

    private static DashboardSnapshot Snapshot(params string[] runners) => new()
    {
        CapturedAt = Now, StartedAt = Now, Version = "1", ProcessId = 1,
        Runners = [.. runners.Select(id => new RunnerState { RunnerId = id, Name = id, Target = "octo/api", Status = RunnerStatus.Listening, ChangedAt = Now })],
    };

    private static string Frame(DashboardSnapshot snapshot, DashboardViewState view, int width, int height)
    {
        var console = new TestConsole().Width(width).Height(height).SupportsUnicode(true);
        console.Write(DashboardView.Render(snapshot, view, width, height, Now));
        return console.Output.Replace("\r\n", "\n", StringComparison.Ordinal);
    }

    private static ConsoleKeyInfo Key(ConsoleKey key) => new('\0', key, false, false, false);
    private static DashboardCommand? Press(DashboardViewState view, DashboardSnapshot snapshot, char key) => new HotkeyController(new Keys()).Handle(new(key, 0, false, false, false), snapshot, view);
    private static void Press(DashboardViewState view, DashboardSnapshot snapshot, ConsoleKey key, int times)
    {
        for (int i = 0; i < times; i++) new HotkeyController(new Keys()).Handle(Key(key), snapshot, view);
    }

    private static async Task UntilAsync(Func<bool> condition)
    {
        for (int i = 0; i < 1000 && !condition(); i++) await Task.Delay(10, Token);
        Assert.True(condition());
    }

    private sealed class Keys(params char[] keys) : IKeyReader
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<char> queue = new(keys);
        internal void Add(char key) => queue.Enqueue(key);
        public bool TryReadKey(out ConsoleKeyInfo key)
        {
            bool found = queue.TryDequeue(out char next);
            key = new(next, 0, false, false, false);
            return found;
        }
    }

    private sealed class Config : IConfigStore
    {
        public Task<BuildPaneConfig> LoadAsync(CancellationToken cancellationToken = default) => Task.FromResult(new BuildPaneConfig { Machines = [Linux, Vm] });
        public Task<BuildPaneConfig> UpdateAsync(Func<BuildPaneConfig, BuildPaneConfig> update, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class Connector : IMachineConnector
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<string> calls = new();
        internal Dictionary<string, Func<Task<MachineConnection>>> Answers { get; } = [];
        internal int Calls(string name) => calls.Count(call => call == name);

        public Task<MachineConnection> ConnectAsync(MachineProfile machine, CancellationToken cancellationToken = default)
        {
            calls.Enqueue(machine.Name);
            return Answers[machine.Name]().WaitAsync(cancellationToken);
        }
    }

    private sealed class Source(DashboardSnapshot snapshot) : IDashboardSource
    {
        private readonly Channel<LogEntry> logs = Channel.CreateUnbounded<LogEntry>();
        private readonly TaskCompletionSource<string?> completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal DashboardSnapshot Snapshot { get; set; } = snapshot;
        internal List<DashboardCommand> Commands { get; } = [];
        internal bool Disposed { get; private set; }
        internal int Unread => logs.Reader.Count;
        public DashboardMode Mode => DashboardMode.Attached;
        public DashboardSnapshot Current => Snapshot;
        public Task<string?> Completion => completion.Task;
        internal void Log(LogEntry entry) => logs.Writer.TryWrite(entry);
        internal void Complete(string? reason) { completion.TrySetResult(reason); logs.Writer.TryComplete(); }
        public IAsyncEnumerable<LogEntry> ReadLogsAsync(CancellationToken cancellationToken = default) => logs.Reader.ReadAllAsync(cancellationToken);
        public Task<DashboardCommandResult> SendAsync(DashboardCommand command, CancellationToken cancellationToken = default) { Commands.Add(command); return Task.FromResult(new DashboardCommandResult(true)); }
        public ValueTask DisposeAsync() { Disposed = true; return ValueTask.CompletedTask; }
    }
}
