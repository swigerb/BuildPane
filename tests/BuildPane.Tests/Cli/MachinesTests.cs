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
    public void Runners_of_a_view_only_machine_take_no_commands()
    {
        DashboardSnapshot local = Snapshot("runner"), remote = Snapshot("runner");
        var job = new JobExecution { Id = Guid.NewGuid(), RunnerId = "runner", JobName = "build", StartedAt = Now };
        remote = remote with { Runners = [remote.Runners[0] with { Status = RunnerStatus.Busy, CurrentJob = job }] };
        DashboardViewState view = View(new MachineState(Linux with { ViewOnly = true }, MachineStatus.Connected, remote));
        view.SelectTab(DashboardTab.Runners);
        Press(view, local, ConsoleKey.DownArrow, 1);
        foreach (char key in "rdct")
        {
            view.SetNotice(null);
            Assert.Null(Press(view, local, key));
            Assert.StartsWith(key == 't' ? "To see its processes run: buildpane watch --machine linux" : "linux is view only", view.Notice);
            Assert.Null(view.CancelRequest);
            Assert.Null(view.MachineRequest);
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
    public async Task A_dashboard_of_a_view_only_machine_shows_processes_and_refuses_the_rest()
    {
        DashboardSnapshot snapshot = Snapshot("runner");
        var job = new JobExecution { Id = Guid.NewGuid(), RunnerId = "runner", JobName = "build", StartedAt = Now };
        snapshot = snapshot with { Runners = [snapshot.Runners[0] with { Status = RunnerStatus.Busy, CurrentJob = job }] };
        var view = new DashboardViewState { Mode = DashboardMode.Attached, Machine = "linux", MachineViewOnly = true };
        string frame = Frame(snapshot, view, 160, 45);
        Assert.Contains("linux (view only)", frame);
        Assert.DoesNotContain("[R]", frame);
        Assert.DoesNotContain("[D]", frame);
        Assert.DoesNotContain("[C]", frame);
        Assert.Contains("[Q] Detach  [P] Pause  [F] Filter  [H] History  [N] Next  [T] Processes  [?] Help", frame);
        foreach (char key in "rdca")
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
        var viewOnly = new MachineSource(source, Linux with { ViewOnly = true });
        foreach (DashboardCommandKind kind in Enum.GetValues<DashboardCommandKind>())
            Assert.Equal(kind == DashboardCommandKind.ListProcesses, (await viewOnly.SendAsync(new(kind, "runner"), Token)).Accepted);
        Assert.Equal(DashboardCommandKind.ListProcesses, Assert.Single(source.Commands).Kind);
    }

    [Fact]
    public void Changes_on_another_machine_are_asked_first_with_its_name()
    {
        DashboardSnapshot local = Snapshot("runner"), remote = Snapshot("runner");
        DashboardViewState view = View(new MachineState(Linux, MachineStatus.Connected, remote));
        void Show(RunnerStatus status, JobExecution? job = null) =>
            view.Machines.Items = [new(Linux, MachineStatus.Connected, remote with { Runners = [remote.Runners[0] with { Status = status, CurrentJob = job }] })];
        view.SelectTab(DashboardTab.Runners);
        Press(view, local, ConsoleKey.DownArrow, 1);
        foreach ((char key, RunnerStatus status, DashboardCommandKind kind, string question) in new[]
        {
            ('r', RunnerStatus.Listening, DashboardCommandKind.RestartRunner, "Restart a runner on linux?"),
            ('d', RunnerStatus.Listening, DashboardCommandKind.PauseRunner, "Pause a runner on linux?"),
            ('d', RunnerStatus.Paused, DashboardCommandKind.ResumeRunner, "Resume a runner on linux?"),
        })
        {
            Show(status);
            Assert.Null(Press(view, local, key));
            Assert.Contains(question, Frame(local, view, 80, 24));
            Assert.Null(Press(view, local, 'n'));
            Assert.Null(Press(view, local, 'y'));
            Press(view, local, key);
            Assert.Equal(new(kind, "linux/runner"), Press(view, local, 'y'));
            Assert.EndsWith("requested on linux.", view.Notice);
            Assert.Null(Press(view, local, 'y'));
        }

        var job = new JobExecution { Id = Guid.NewGuid(), RunnerId = "runner", JobName = "build", StartedAt = Now };
        Show(RunnerStatus.Listening);
        Press(view, local, 'r');
        Show(RunnerStatus.Busy, job);
        Assert.Null(Press(view, local, 'y'));
        Assert.StartsWith("Restart waits", view.Notice);
        Press(view, local, 'c');
        Assert.Contains("Cancel this job on linux?", Frame(local, view, 80, 24));
        Assert.Equal(new(DashboardCommandKind.CancelJob, "linux/runner", JobId: job.Id), Press(view, local, 'y'));

        foreach (char key in "dc")
        {
            Show(RunnerStatus.Busy, job);
            view.MoveRunner(view.Visible(local), 1);
            Press(view, local, key);
            view.Machines.Items = [new(Linux, MachineStatus.Unreachable)];
            Frame(local, view, 80, 24);
            Assert.Equal("linux is not connected anymore.", view.Notice);
            Assert.Null(view.CancelRequest);
            Assert.Null(view.MachineRequest);
            Assert.Null(Press(view, local, 'y'));
        }
    }

    [Theory]
    [InlineData('r')]
    [InlineData('d')]
    public void A_key_for_a_machine_that_disconnects_does_not_hit_a_runner_here(char key)
    {
        DashboardSnapshot local = Snapshot("near");
        MachineState far = new(Linux, MachineStatus.Connected, Snapshot("far"));
        foreach (bool asked in new[] { false, true })
        {
            DashboardViewState view = View(far);
            view.SelectTab(DashboardTab.Runners);
            Press(view, local, ConsoleKey.DownArrow, 1);
            if (asked) Press(view, local, key);
            view.Machines.Items = [new(Linux, MachineStatus.Unreachable)];
            Frame(local, view, 80, 24);
            Assert.Equal("near", view.FocusedRunnerId);
            // After a short interruption the same runner is selected again.
            view.Machines.Items = [far];
            Frame(local, view, 80, 24);
            Assert.Equal("linux/far", view.FocusedRunnerId);
            view.Machines.Items = [new(Linux, MachineStatus.Unreachable)];
            Frame(local, view, 80, 24);
            Frame(local, view, 80, 24);
            Assert.Null(Press(view, local, key));
            Assert.Equal("linux is not connected anymore.", view.Notice);
            // Now the user knows.
            Assert.Equal("near", Press(view, local, key)?.RunnerId);
        }
    }

    [Fact]
    public void Labels_are_those_of_the_machine_the_runner_is_on()
    {
        DashboardSnapshot remote = Snapshot("far") with { AssignedLabels = ["self-hosted", "macOS", "ARM64"] };
        remote = remote with { Runners = [remote.Runners[0] with { Labels = ["gpu", "macos"] }] };
        DashboardViewState view = View(new MachineState(Linux, MachineStatus.Connected, remote));
        view.SelectTab(DashboardTab.Runners);
        Press(view, Snapshot("near"), ConsoleKey.DownArrow, 1);
        Assert.Contains("Labels: self-hosted, macOS, ARM64, gpu ", Frame(Snapshot("near"), view, 120, 30));
        Assert.Contains("self-hosted, macOS, ARM64, gpu", Frame(remote, new DashboardViewState { Machine = "linux" }, 160, 45));
    }

    [Fact]
    public void A_question_that_does_not_fit_cannot_be_confirmed()
    {
        MachineProfile longName = Linux with { Name = "build-server-europe-west-number1" };
        DashboardViewState view = View(new MachineState(longName, MachineStatus.Connected, Snapshot("far")));
        view.SelectTab(DashboardTab.Machines);
        Press(view, Snapshot("near"), ConsoleKey.DownArrow, 1);
        foreach ((int width, int height, bool sent) in new[] { (40, 24, false), (80, 2, false), (80, 24, true) })
        {
            Frame(Snapshot("near"), view, 80, 24);
            Press(view, Snapshot("near"), 'd');
            Frame(Snapshot("near"), view, width, height);
            Assert.Equal(sent, Press(view, Snapshot("near"), 'y') is not null);
            if (!sent) Assert.StartsWith("Enlarge", view.Notice);
        }
    }

    [Fact]
    public async Task The_monitor_sends_to_the_named_machine_and_never_changes_a_view_only_one()
    {
        var connector = new Connector();
        Source first = new(Snapshot("runner")), second = new(Snapshot("runner")), look = new(Snapshot("runner"));
        connector.Answers["linux"] = () => Task.FromResult(new MachineConnection(MachineStatus.Connected, first));
        connector.Answers["build-vm"] = () => Task.FromResult(new MachineConnection(MachineStatus.Connected, second));
        connector.Answers["look"] = () => Task.FromResult(new MachineConnection(MachineStatus.Connected, look));
        var monitor = new MachinesMonitor([Linux, Vm, Vm with { Name = "look", ViewOnly = true }], connector, new FakeTimeProvider(Now));
        using var stop = new CancellationTokenSource();
        Task running = monitor.RunAsync(stop.Token);
        await UntilAsync(() => monitor.Current.All(machine => machine.Snapshot is not null));
        var pause = new DashboardCommand(DashboardCommandKind.PauseRunner, "runner");
        Assert.True((await monitor.SendAsync("build-vm", pause, Token)).Accepted);
        Assert.False((await monitor.SendAsync("look", pause, Token)).Accepted);
        Assert.False((await monitor.SendAsync("other", pause, Token)).Accepted);
        Assert.Equal(pause, Assert.Single(second.Commands));
        Assert.Empty(first.Commands);
        Assert.Empty(look.Commands);
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
    }

    [Fact]
    public void Keys_on_the_machines_tab_ask_about_its_only_runner_or_let_one_be_selected()
    {
        DashboardSnapshot local = Snapshot("near");
        DashboardViewState view = View(new(Linux, MachineStatus.Connected, Snapshot("far")), new(Vm, MachineStatus.Connected, Snapshot("a", "b")),
            new(Vm with { Name = "look", ViewOnly = true }, MachineStatus.Connected, Snapshot("x")), new(Vm with { Name = "gone" }, MachineStatus.Unreachable));
        view.SelectTab(DashboardTab.Machines);
        Assert.Null(Press(view, local, 'r'));
        Assert.Equal((DashboardTab.Machines, null), (view.Tab, view.Notice));
        Press(view, local, ConsoleKey.DownArrow, 1);
        Assert.Null(Press(view, local, 'd'));
        Assert.Equal((DashboardTab.Runners, "linux/far"), (view.Tab, view.FocusedRunnerId));
        Assert.Contains("Pause a runner on linux?", Frame(local, view, 120, 30));
        Assert.Equal(new(DashboardCommandKind.PauseRunner, "linux/far"), Press(view, local, 'y'));

        view.SelectTab(DashboardTab.Machines);
        Press(view, local, ConsoleKey.DownArrow, 1);
        Assert.Null(Press(view, local, 'r'));
        Assert.Equal((DashboardTab.Runners, "build-vm/a", "Select a runner of build-vm, then press R again."), (view.Tab, view.FocusedRunnerId, view.Notice));
        Assert.Null(view.MachineRequest);

        view.SelectTab(DashboardTab.Machines);
        Press(view, local, ConsoleKey.DownArrow, 1);
        Press(view, local, 'c');
        Assert.StartsWith("look is view only", view.Notice);
        Press(view, local, ConsoleKey.DownArrow, 1);
        Press(view, local, 'c');
        Assert.Equal((DashboardTab.Machines, "gone is not connected."), (view.Tab, view.Notice));
    }

    [Fact]
    public void A_dashboard_of_another_machine_names_it_in_every_question()
    {
        DashboardSnapshot snapshot = Snapshot("runner");
        var job = new JobExecution { Id = Guid.NewGuid(), RunnerId = "runner", JobName = "build", StartedAt = Now };
        DashboardSnapshot busy = snapshot with { Runners = [snapshot.Runners[0] with { Status = RunnerStatus.Busy, CurrentJob = job }] };
        var view = new DashboardViewState { Mode = DashboardMode.Attached, Machine = "linux" };
        Assert.Contains("[R] Restart", Frame(snapshot, view, 160, 45));
        Press(view, snapshot, 'r');
        Assert.Contains("Restart a runner on linux?", Frame(snapshot, view, 160, 45));
        Assert.Equal(new(DashboardCommandKind.RestartRunner, "runner"), Press(view, snapshot, 'y'));
        Press(view, snapshot, 'a');
        Assert.Contains("All runners on linux?", Frame(snapshot, view, 160, 45));
        Press(view, snapshot, 'n');
        Press(view, busy, 't');
        view.Processes.Update(view.Processes.Target!.Value, new(true) { Processes = [new(new(7, 1), 0, "node", null, 1, 1, Now)] });
        Frame(busy, view, 160, 45);
        Press(view, busy, 'k');
        Assert.Contains("End node (7) on linux and everything", Frame(busy, view, 160, 45));
    }

    [Fact]
    public async Task The_dashboard_sends_a_change_to_the_right_machine_and_tells_what_came_of_it()
    {
        var connector = new Connector();
        var remote = new Source(Snapshot("runner")) { Answer = new(false, "The running daemon is too old to pause or resume runners.") };
        connector.Answers["linux"] = () => Task.FromResult(new MachineConnection(MachineStatus.Connected, remote));
        var near = new Source(Snapshot("runner"));
        var console = new LiveConsole(160, 30);
        var keys = new Keys('5');
        Task<string?> running = new DashboardApp(console, near, keys, TimeProvider.System, machines: new(new([Linux], connector, TimeProvider.System))).RunAsync(Token);
        await UntilAsync(() => console.Output.Contains("Connected", StringComparison.Ordinal));
        // The arrow for the selection.
        keys.Add('\0');
        keys.Add('d');
        await UntilAsync(() => console.Output.Contains("Pause a runner on linux?", StringComparison.Ordinal));
        keys.Add('y');
        await UntilAsync(() => console.Output.Contains("linux: The running daemon is too old to pause", StringComparison.Ordinal));
        Assert.Equal(new(DashboardCommandKind.PauseRunner, "runner"), Assert.Single(remote.Commands));
        Assert.Empty(near.Commands);
        keys.Add('q');
        await running.WaitAsync(TimeSpan.FromSeconds(10), Token);
    }

    [Fact]
    public async Task A_connection_lost_during_a_change_leaves_its_outcome_open()
    {
        var source = new Source(Snapshot("runner")) { Answer = new(false, "The daemon connection was lost.") };
        await using var machine = new MachineSource(source, Linux);
        Assert.Equal("linux: The daemon connection was lost.", (await machine.SendAsync(new(DashboardCommandKind.RestartRunner, "runner"), Token)).Message);
        source.Complete("gone");
        DashboardCommandResult result = await machine.SendAsync(new(DashboardCommandKind.RestartRunner, "runner"), Token);
        Assert.Equal((false, "The connection to linux was lost, so it is not known whether this was done."), (result.Accepted, result.Message));
        Assert.False((await machine.SendAsync(new(DashboardCommandKind.Shutdown), Token)).Accepted);
        Assert.Equal(2, source.Commands.Count);

        var monitor = new MachinesMonitor([Linux], new Connector(), new FakeTimeProvider(Now));
        Assert.Equal(new(false, "linux is not connected."), await monitor.SendAsync("linux", new(DashboardCommandKind.RestartRunner, "runner"), Token));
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
        Assert.Contains("linux  |  WSL Ubuntu  |  BuildPane 9.8.7", frame);
        Assert.DoesNotContain("view only", frame);
        Assert.Contains("● b  Listening", frame);
        foreach (char key in "ntxo") Assert.Null(Press(view, local, key));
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
        var console = new LiveConsole(120, 30);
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
        var console = new LiveConsole(120, 30);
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
            // A zero is the down arrow.
            key = new(next, found && next == '\0' ? ConsoleKey.DownArrow : 0, false, false, false);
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
        internal DashboardCommandResult Answer { get; init; } = new(true);
        internal bool Disposed { get; private set; }
        internal int Unread => logs.Reader.Count;
        public DashboardMode Mode => DashboardMode.Attached;
        public DashboardSnapshot Current => Snapshot;
        public Task<string?> Completion => completion.Task;
        internal void Log(LogEntry entry) => logs.Writer.TryWrite(entry);
        internal void Complete(string? reason) { completion.TrySetResult(reason); logs.Writer.TryComplete(); }
        public IAsyncEnumerable<LogEntry> ReadLogsAsync(CancellationToken cancellationToken = default) => logs.Reader.ReadAllAsync(cancellationToken);
        public Task<DashboardCommandResult> SendAsync(DashboardCommand command, CancellationToken cancellationToken = default) { Commands.Add(command); return Task.FromResult(Answer); }
        public ValueTask DisposeAsync() { Disposed = true; return ValueTask.CompletedTask; }
    }
}
