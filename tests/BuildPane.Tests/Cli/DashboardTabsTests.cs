using BuildPane.Cli.Dashboard;
using BuildPane.Cli.Dashboard.Panes;
using BuildPane.Core.Models;
using Spectre.Console.Rendering;
using Spectre.Console.Testing;

namespace BuildPane.Tests.Cli;

public sealed class DashboardTabsTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 23, 20, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Tab_shift_tab_numbers_and_h_move_between_tabs()
    {
        DashboardSnapshot snapshot = Snapshot(3);
        var view = new DashboardViewState();
        Assert.Equal(DashboardTab.Overview, view.Tab);
        foreach (DashboardTab expected in new[] { DashboardTab.Runners, DashboardTab.Builds, DashboardTab.History, DashboardTab.Machines, DashboardTab.Overview })
        {
            Press(view, snapshot, ConsoleKey.Tab);
            Assert.Equal(expected, view.Tab);
        }
        Press(view, snapshot, ConsoleKey.Tab, shift: true);
        Assert.Equal(DashboardTab.Machines, view.Tab);
        Press(view, snapshot, '2');
        Assert.Equal(DashboardTab.Runners, view.Tab);
        Press(view, snapshot, '1');
        Assert.Equal(DashboardTab.Overview, view.Tab);
        Press(view, snapshot, '9');
        Press(view, snapshot, '0');
        Assert.Equal(DashboardTab.Overview, view.Tab);
        Press(view, snapshot, 'h');
        Assert.Equal(DashboardTab.History, view.Tab);
        Press(view, snapshot, ConsoleKey.Escape);
        Assert.Equal(DashboardTab.Overview, view.Tab);
        Press(view, snapshot, '2');
        Press(view, snapshot, ConsoleKey.Escape);
        Assert.Equal(DashboardTab.Overview, view.Tab);
    }

    [Theory]
    [InlineData(80, 24)]
    [InlineData(160, 45)]
    public void Help_shows_every_shortcut(int width, int height)
    {
        var view = new DashboardViewState();
        view.ToggleHelp();
        string frame = Frame(Snapshot(2), view, width, height);
        Assert.Contains("Tab/Shift+Tab", frame);
        Assert.Contains("Toggle this help", frame);
        Assert.Contains("Live Output", frame);
    }

    [Fact]
    public void Tab_definitions_follow_enum_order() =>
        Assert.Equal(Enum.GetValues<DashboardTab>(), DashboardTabs.All.Select(tab => tab.Tab));

    [Fact]
    public void Switching_tabs_closes_help_and_cancels_a_pending_rerun_confirmation()
    {
        DashboardSnapshot snapshot = Snapshot(2);
        var view = new DashboardViewState();
        Press(view, snapshot, '?');
        Press(view, snapshot, '4');
        Assert.False(view.HelpOpen);
        Press(view, snapshot, ConsoleKey.Enter);
        Press(view, snapshot, 'x');
        Assert.True(view.HistoryConfirm);
        Press(view, snapshot, ConsoleKey.Tab);
        Press(view, snapshot, '4');
        Assert.False(view.HistoryConfirm);
        var controller = new HotkeyController(new NoKeys());
        controller.Handle(new('y', ConsoleKey.Y, false, false, false), snapshot, view);
        Assert.False(controller.RerunRequested);
    }

    [Fact]
    public void Runners_tab_scrolls_through_every_runner_and_keeps_its_selection()
    {
        DashboardSnapshot snapshot = Snapshot(40);
        var view = new DashboardViewState();
        Press(view, snapshot, '2');
        var seen = new HashSet<string>();
        for (int index = 0; index < 40; index++)
        {
            string frame = Frame(snapshot, view, 80, 24);
            Assert.Contains($">runner-{index:00}", frame);
            seen.UnionWith(snapshot.Runners.Select(runner => runner.RunnerId).Where(id => frame.Contains(id, StringComparison.Ordinal)));
            Press(view, snapshot, ConsoleKey.DownArrow);
        }
        Assert.Equal(40, seen.Count);
        Press(view, snapshot, ConsoleKey.PageUp);
        Assert.Equal("runner-31", view.FocusedRunnerId);
        Press(view, snapshot, '4');
        Press(view, snapshot, '1');
        Assert.Null(view.FocusedRunnerId);
        Press(view, snapshot, '2');
        Assert.Equal("runner-31", view.FocusedRunnerId);

        // More than the six rows the fleet list on Overview is limited to.
        string wide = Frame(snapshot, view, 160, 45);
        Assert.True(snapshot.Runners.Count(runner => wide.Contains(runner.RunnerId, StringComparison.Ordinal)) > 20);
    }

    [Fact]
    public void Runners_selection_follows_identity_and_moves_to_a_neighbor_when_the_runner_is_removed()
    {
        DashboardSnapshot snapshot = Snapshot(4);
        var view = new DashboardViewState();
        Press(view, snapshot, '2');
        Press(view, snapshot, ConsoleKey.DownArrow);
        Assert.Equal("runner-01", view.FocusedRunnerId);
        DashboardSnapshot reordered = snapshot with { Runners = [.. snapshot.Runners.Reverse()] };
        view.SyncRunners(reordered);
        Assert.Equal("runner-01", view.FocusedRunnerId);
        DashboardSnapshot removed = reordered with { Runners = [.. reordered.Runners.Where(runner => runner.RunnerId != "runner-01")] };
        Assert.Contains(">runner-00", Frame(removed, view, 80, 24));
        DashboardSnapshot none = snapshot with { Runners = [] };
        Assert.Contains("No runners configured", Frame(none, view, 80, 24));
        foreach (ConsoleKey key in new[] { ConsoleKey.DownArrow, ConsoleKey.UpArrow, ConsoleKey.Enter }) Press(view, none, key);
        Press(view, none, 'n');
    }

    [Theory]
    [InlineData('r')]
    [InlineData('d')]
    public void Overview_hotkeys_do_not_fall_back_to_the_last_runner_when_the_focused_one_was_just_removed(char key)
    {
        DashboardSnapshot snapshot = Snapshot(2);
        var view = new DashboardViewState();
        Press(view, snapshot, 'n');
        DashboardSnapshot left = snapshot with { Runners = [snapshot.Runners[1]] };
        Assert.Null(Press(view, left, key));
        Assert.Contains("was removed", view.Notice);
        Assert.Equal("runner-01", Press(view, left, key)?.RunnerId);
        Press(view, snapshot, 'n');
        Assert.Null(Press(view, left, 'c'));
        Assert.Null(view.CancelRequest);
    }

    [Fact]
    public void Removing_the_runner_focused_on_overview_keeps_the_runners_selection()
    {
        DashboardSnapshot snapshot = Snapshot(3);
        var view = new DashboardViewState();
        Press(view, snapshot, 'n');
        Assert.Equal("runner-00", view.FocusedRunnerId);
        Press(view, snapshot, '2');
        Press(view, snapshot, ConsoleKey.DownArrow);
        view.SyncRunners(snapshot with { Runners = [.. snapshot.Runners.Skip(1)] });
        Assert.Equal("runner-01", view.FocusedRunnerId);
        Press(view, snapshot, '1');
        Assert.Null(view.FocusedRunnerId);
    }

    [Theory]
    [InlineData('r')]
    [InlineData('d')]
    public void Runner_hotkeys_never_act_on_the_neighbor_of_a_runner_that_was_just_removed(char key)
    {
        DashboardSnapshot snapshot = Snapshot(3);
        var view = new DashboardViewState();
        Press(view, snapshot, '2');
        Press(view, snapshot, ConsoleKey.DownArrow);
        DashboardSnapshot empty = snapshot with { Runners = [] };
        Assert.Null(Press(view, empty, key));
        Frame(empty, view, 80, 24);
        Assert.Equal("runner-01", view.FocusedRunnerId);
        DashboardSnapshot removed = snapshot with { Runners = [snapshot.Runners[0], snapshot.Runners[2]] };
        Assert.Null(Press(view, removed, key));
        Assert.Contains("was removed", view.Notice);
        Assert.Equal("runner-02", view.FocusedRunnerId);
        Assert.Equal("runner-02", Press(view, removed, key)?.RunnerId);
    }

    [Fact]
    public void A_terminal_too_low_for_the_cancel_question_neither_asks_nor_confirms()
    {
        DashboardSnapshot snapshot = Snapshot(1);
        var job = new JobExecution { Id = Guid.NewGuid(), RunnerId = snapshot.Runners[0].RunnerId, JobName = "build", StartedAt = Now };
        snapshot = snapshot with { Runners = [snapshot.Runners[0] with { Status = RunnerStatus.Busy, CurrentJob = job }] };
        var view = new DashboardViewState();
        Frame(snapshot, view, 80, 2);
        Assert.Null(Press(view, snapshot, 'c'));
        Assert.Null(view.CancelRequest);

        Assert.Contains("Cancel this job?", AskAt(3));
        // The terminal shrinks while the question is open.
        Frame(snapshot, view, 80, 2);
        Assert.Null(Press(view, snapshot, 'y'));
        Assert.Null(view.CancelRequest);

        Assert.Contains("Cancel this job?", AskAt(3));
        Assert.Equal(DashboardCommandKind.CancelJob, Press(view, snapshot, 'y')?.Kind);

        string AskAt(int height)
        {
            Frame(snapshot, view, 80, height);
            Press(view, snapshot, 'c');
            return Frame(snapshot, view, 80, height);
        }
    }

    [Fact]
    public void C_on_the_runners_tab_cancels_only_the_job_of_its_selection()
    {
        DashboardSnapshot snapshot = Snapshot(3);
        JobExecution Job(int index) => new() { Id = new Guid(100 + index, 0, 0, new byte[8]), RunnerId = $"runner-{index:00}", JobName = "build", StartedAt = Now };
        snapshot = snapshot with { Runners = [.. snapshot.Runners.Select((runner, index) => runner with { Status = RunnerStatus.Busy, CurrentJob = Job(index) })] };
        var view = new DashboardViewState();
        Press(view, snapshot, '2');
        Press(view, snapshot, ConsoleKey.DownArrow);
        Assert.Null(Press(view, snapshot, 'c'));
        Assert.Equal(("runner-01", Job(1).Id), view.CancelRequest);
        Assert.Contains("Cancel this job?", Frame(snapshot, view, 80, 24));
        Assert.Equal(new DashboardCommand(DashboardCommandKind.CancelJob, "runner-01", JobId: Job(1).Id), Press(view, snapshot, 'y'));

        // Moving to another runner or tab withdraws the question.
        Press(view, snapshot, 'c');
        Press(view, snapshot, ConsoleKey.DownArrow);
        Assert.Null(view.CancelRequest);
        Press(view, snapshot, 'c');
        Press(view, snapshot, '1');
        Assert.Null(view.CancelRequest);
        Press(view, snapshot, '2');

        // The neighbor of a removed runner is never asked about right away.
        DashboardSnapshot removed = snapshot with { Runners = [.. snapshot.Runners.Take(2)] };
        Assert.Null(Press(view, removed, 'c'));
        Assert.Null(view.CancelRequest);
        Assert.Contains("was removed", view.Notice);
    }

    [Fact]
    public void Runner_hotkeys_on_the_runners_tab_use_its_selection_and_enter_opens_it_on_overview()
    {
        DashboardSnapshot snapshot = Snapshot(3);
        var view = new DashboardViewState();
        Press(view, snapshot, '2');
        Press(view, snapshot, ConsoleKey.DownArrow);
        DashboardCommand? restart = Press(view, snapshot, 'r');
        Assert.Equal(DashboardCommandKind.RestartRunner, restart?.Kind);
        Assert.Equal("runner-01", restart?.RunnerId);
        Press(view, snapshot, 'n');
        Assert.Equal("runner-02", Press(view, snapshot, 'd')?.RunnerId);
        Press(view, snapshot, 'n');
        Assert.Equal("runner-00", view.FocusedRunnerId);
        Press(view, snapshot, ConsoleKey.DownArrow);

        Press(view, snapshot, '1');
        Assert.Null(Press(view, snapshot, 'r'));
        Assert.Contains("Select a runner", view.Notice);
        Press(view, snapshot, '2');
        Press(view, snapshot, ConsoleKey.Enter);
        Assert.Equal(DashboardTab.Overview, view.Tab);
        Assert.Equal("runner-01", view.FocusedRunnerId);
    }

    [Fact]
    public void Paused_filtered_output_keeps_a_scroll_position_for_each_tab()
    {
        DashboardSnapshot snapshot = Snapshot(2);
        var view = new DashboardViewState();
        for (int index = 1; index <= 60; index++)
            view.Logs.Add(new(index, Now, index % 2 == 0 ? "runner-00" : "runner-01", LogSource.Stdout, LogSeverity.Warning, $"line {index}"));
        Frame(snapshot, view, 80, 24);
        Press(view, snapshot, 'p');
        Press(view, snapshot, 'f');
        for (int index = 0; index < 45; index++) Press(view, snapshot, ConsoleKey.UpArrow);
        Assert.Equal(45, view.Logs.Offset);
        Press(view, snapshot, '2');
        Assert.Contains("[PAUSED 0/30]", Frame(snapshot, view, 80, 24));
        Press(view, snapshot, '1');
        Assert.Contains("[PAUSED 45/60]", Frame(snapshot, view, 80, 24));
        Assert.True(view.WarningsOnly);
        Press(view, snapshot, '2');
        Press(view, snapshot, ConsoleKey.End);
        Press(view, snapshot, '1');
        Assert.Contains("[LIVE]", Frame(snapshot, view, 80, 24));
    }

    [Fact]
    public void History_keeps_its_open_run_and_scroll_position()
    {
        DashboardSnapshot snapshot = Snapshot(1);
        JobExecution run = snapshot.RecentRuns[1] with { LogExcerpt = string.Join('\n', Enumerable.Range(0, 20).Select(line => $"excerpt {line}")) };
        var view = new DashboardViewState();
        Press(view, snapshot, 'h');
        Press(view, snapshot, ConsoleKey.DownArrow);
        Press(view, snapshot, ConsoleKey.Enter);
        view.SetHistoryDetail(run.Id, run);
        Press(view, snapshot, ConsoleKey.DownArrow);
        Press(view, snapshot, ConsoleKey.DownArrow);
        Press(view, snapshot, ConsoleKey.Tab);
        Press(view, snapshot, 'h');
        Assert.Equal(run.Id, view.HistorySelection);
        Assert.Equal(2, view.HistoryOffset);
        Press(view, snapshot, ConsoleKey.Escape);
        Assert.Equal(1, view.HistoryIndex);
    }

    [Fact]
    public void Bar_marks_the_active_tab_counts_runners_that_need_attention_and_shortens()
    {
        DashboardSnapshot snapshot = Snapshot(5);
        Assert.DoesNotContain("!", Bar(snapshot, DashboardTab.Overview, 80));
        RunnerStatus[] statuses = [RunnerStatus.Faulted, RunnerStatus.NeedsRegistration, RunnerStatus.BackingOff, RunnerStatus.Paused, RunnerStatus.Stopped];
        snapshot = snapshot with { Runners = [.. snapshot.Runners.Select((runner, index) => runner with { Status = statuses[index] })] };
        Assert.StartsWith(" 1 Overview [2 Runners !3] 3 Builds  4 History  5 Machines ", Bar(snapshot, DashboardTab.Runners, 80));
        Assert.Contains("[Tab] next", Bar(snapshot, DashboardTab.Runners, 80));
        Assert.StartsWith(" 1 View [2 Run !3] 3 Bld  4 Hist  5 Mach ", Bar(snapshot, DashboardTab.Runners, 44));
        Assert.StartsWith(" 1 [2 Run !3] 3  4  5 ", Bar(snapshot, DashboardTab.Runners, 24));
        Assert.StartsWith(" 1 [2 !3] 3  4  5 ", Bar(snapshot, DashboardTab.Runners, 18));
        for (int width = 1; width <= 60; width++)
            foreach (DashboardTab tab in Enum.GetValues<DashboardTab>())
                Assert.Equal(width, new Segment(Bar(snapshot, tab, width)).CellCount());
    }

    [Theory]
    [InlineData(DashboardMode.Local)]
    [InlineData(DashboardMode.Attached)]
    public void Every_tab_fits_every_terminal_size(DashboardMode mode)
    {
        DashboardSnapshot snapshot = Snapshot(12);
        snapshot = snapshot with
        {
            Runners = [snapshot.Runners[0] with { RunnerId = new string('長', 40), Name = new string('n', 200), Status = RunnerStatus.Faulted, Message = "[red]broken[/]\u001b[31m" + new string('m', 300) },
                .. snapshot.Runners.Skip(1)],
        };
        foreach ((int width, int height) in new[] { (1, 1), (2, 3), (5, 5), (10, 8), (20, 10), (40, 12), (60, 20), (80, 24), (100, 30), (120, 11), (120, 12), (120, 13), (160, 12), (160, 45) })
        {
            foreach (DashboardTab tab in Enum.GetValues<DashboardTab>())
            {
                var view = new DashboardViewState { Mode = mode };
                view.SelectTab(tab);
                string[] lines = Frame(snapshot, view, width, height).Split('\n', StringSplitOptions.RemoveEmptyEntries);
                Assert.True(lines.Length <= height);
                Assert.All(lines, line => Assert.True(new Segment(line).CellCount() <= width, $"{width}x{height} {tab}: {line}"));
                Assert.All(lines, line => Assert.DoesNotContain('\u001b', line));
                if (width >= 80 && height >= 12)
                {
                    Assert.Contains($"[{(int)tab + 1} {tab}", lines[2]);
                    Assert.Contains("Live Output", string.Join('\n', lines));
                }
                if (width >= 120 && height <= 13)
                {
                    string content = tab switch { DashboardTab.Runners => "Faulted", DashboardTab.History => "Runs 0", DashboardTab.Builds => "not available", DashboardTab.Machines => "this computer", _ => "Runner n" };
                    Assert.Contains(content, string.Join('\n', lines));
                }
                if (width >= 80 && height >= 24 && tab == DashboardTab.Runners) Assert.Contains("[red]broken[/]", string.Join('\n', lines));
            }
        }
    }

    private static DashboardCommand? Press(DashboardViewState view, DashboardSnapshot snapshot, char key) =>
        new HotkeyController(new NoKeys()).Handle(new(key, (ConsoleKey)0, false, false, false), snapshot, view);

    private static void Press(DashboardViewState view, DashboardSnapshot snapshot, ConsoleKey key, bool shift = false) =>
        new HotkeyController(new NoKeys()).Handle(new(key == ConsoleKey.Tab ? '\t' : '\0', key, shift, false, false), snapshot, view);

    private static string Bar(DashboardSnapshot snapshot, DashboardTab tab, int width)
    {
        var console = new TestConsole().Width(width).SupportsUnicode(true);
        console.Write(TabBar.Render(snapshot, tab, width));
        return console.Output.TrimEnd('\r', '\n');
    }

    private static string Frame(DashboardSnapshot snapshot, DashboardViewState view, int width, int height)
    {
        var console = new TestConsole().Width(width).Height(height).SupportsUnicode(true);
        console.Write(DashboardView.Render(snapshot, view, width, height, Now));
        return console.Output.Replace("\r\n", "\n", StringComparison.Ordinal);
    }

    private static DashboardSnapshot Snapshot(int runners) => new()
    {
        CapturedAt = Now, StartedAt = Now.AddHours(-1), Version = "1.2.3", ProcessId = 42,
        Runners = [.. Enumerable.Range(0, runners).Select(index => new RunnerState
        {
            RunnerId = $"runner-{index:00}", Name = $"runner-{index:00}", Target = "octo/api", Status = RunnerStatus.Listening, ChangedAt = Now,
        })],
        RecentRuns = [.. Enumerable.Range(0, 3).Select(index => new JobExecution
        {
            Id = new Guid(index + 1, 0, 0, new byte[8]), RunnerId = "past", JobName = $"job-{index}", Repository = "octo/api", RunId = index + 1,
            StartedAt = Now.AddMinutes(-10 - index), CompletedAt = Now.AddMinutes(-9 - index), Result = JobResult.Failed,
        })],
    };

    private sealed class NoKeys : IKeyReader
    {
        public bool TryReadKey(out ConsoleKeyInfo key) { key = default; return false; }
    }
}
