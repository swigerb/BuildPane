using BuildPane.Cli.Dashboard;
using BuildPane.Core.Models;
using Spectre.Console.Testing;

namespace BuildPane.Tests.Cli;

public sealed class ProcessesViewTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 28, 12, 0, 0, TimeSpan.Zero);
    private readonly DashboardViewState view = new();
    private readonly DashboardSnapshot snapshot = Snapshot(Guid.NewGuid());

    [Theory]
    [InlineData(80, 24, '1')]
    [InlineData(160, 45, '1')]
    [InlineData(80, 24, '2')]
    [InlineData(160, 45, '2')]
    public void Shows_processes_and_asks_before_ending_one(int width, int height, char tab)
    {
        Open(tab);
        Assert.Contains("Reading processes", Frame(width, height));
        Load(Process(10, 0, "bash", "bash -e script.sh"), Process(11, 1, "dotnet", "dotnet build <Project> [x]", 62, 2_147_483_648));
        string frame = Frame(width, height);
        Assert.Contains("Processes of build on pc", frame);
        Assert.Contains("dotnet build <Project> [x]", frame);
        Assert.Contains("62%", frame);
        Assert.Contains("2GiB", frame);
        Assert.Contains("01:30", frame);

        Assert.Null(Press(ConsoleKey.DownArrow));
        Assert.Null(Press('k'));
        Assert.Contains("[Y] Yes  [N] No  End dotnet (11)", Frame(width, height));
        DashboardCommand command = Press('y')!;
        Assert.Equal((DashboardCommandKind.EndProcess, "pc", snapshot.Runners[0].CurrentJob!.Id, new ProcessReference(11, 11)), (command.Kind, command.RunnerId, command.JobId, command.Process));
        Assert.Null(Press('y'));
    }

    [Fact]
    public void The_question_is_about_the_process_it_named()
    {
        Open('1');
        Load(Process(10, 0, "bash"), Process(11, 0, "node"));
        Frame(80, 24);
        Press(ConsoleKey.DownArrow);
        Press('k');
        // The list changes under the question.
        Load(Process(5, 0, "new"), Process(10, 0, "bash"), Process(11, 0, "node"));
        Assert.Equal(11, Press('y')!.Process!.Id);
        Press('k');
        Load(Process(5, 0, "new"));
        Assert.Null(view.Processes.Confirming);
        Assert.Null(Press('y'));
        foreach (char other in "nq") { Press('k'); Assert.NotNull(view.Processes.Confirming); Press(other); Assert.Null(view.Processes.Confirming); }
    }

    [Fact]
    public void Nothing_is_asked_while_the_view_is_covered_or_too_small()
    {
        Open('1');
        Load(Process(10, 0, "bash"));
        Press('?');
        Frame(80, 24);
        Press('k');
        Assert.Null(view.Processes.Confirming);
        Press('?');
        Frame(80, 2);
        Press('k');
        Assert.Null(view.Processes.Confirming);
        Frame(80, 24);
        Press('k');
        Frame(80, 2);
        Assert.Null(Press('y'));
    }

    [Fact]
    public void Closes_with_its_job_its_tab_or_escape()
    {
        Open('1');
        Load(Process(10, 0, "bash"));
        Frame(80, 24);
        Press('k');
        var next = Snapshot(Guid.NewGuid());
        // The answer comes just after the job ended and another one began.
        Assert.Null(new HotkeyController(new NoKeys()).Handle(new('y', ConsoleKey.Y, false, false, false), next, view));
        Assert.Null(view.Processes.Target);
        Assert.Contains("already finished", view.Notice);

        foreach (Action close in new Action[] { () => Press(ConsoleKey.Escape), () => Press('t'), () => Press('4') })
        {
            Open('1');
            close();
            Assert.Null(view.Processes.Target);
        }
        view.SelectTab(DashboardTab.Overview);
        DashboardSnapshot idle = snapshot with { Runners = [snapshot.Runners[0] with { CurrentJob = null }] };
        new HotkeyController(new NoKeys()).Handle(new('t', ConsoleKey.T, false, false, false), idle, view);
        Assert.Null(view.Processes.Target);
        Assert.Contains("no active job", view.Notice);
    }

    [Fact]
    public void A_late_answer_for_another_job_is_ignored_and_a_refusal_is_shown()
    {
        Open('1');
        view.Processes.Update(("pc", Guid.NewGuid()), new(true) { Processes = [Process(1, 0, "other")] });
        Assert.Null(view.Processes.Items);
        view.Processes.Update(view.Processes.Target!.Value, new(false, "The running daemon is too old."));
        Assert.Contains("too old", Frame(80, 24));
        Load();
        Assert.Contains("not running any process", Frame(80, 24));
    }

    [Fact]
    public void Any_size_renders_and_long_lists_scroll()
    {
        Open('1');
        Load([.. Enumerable.Range(1, 200).Select(id => Process(id, id % 30, "process-" + id, new string('漢', 200), 100, long.MaxValue))]);
        for (int width = 1; width <= 90; width += 3)
            for (int height = 1; height <= 30; height++)
            {
                Frame(width, height);
                Press('k');
                Frame(width, height);
                Press('n');
            }
        for (int index = 1; index < 200; index++) Press(ConsoleKey.DownArrow);
        Assert.Contains(">", Frame(80, 24));
        Assert.Equal(199, view.Processes.SelectedIndex);
        Assert.Contains("200 ", Frame(80, 24));
    }

    [Fact]
    public void Runners_tab_shows_what_a_busy_runner_uses()
    {
        view.SelectTab(DashboardTab.Runners);
        Assert.Contains("41% 1.5GiB", Frame(80, 24));
    }

    private void Open(char tab)
    {
        Press(tab);
        Press('t');
        Assert.NotNull(view.Processes.Target);
    }

    private void Load(params JobProcess[] items) => view.Processes.Update(view.Processes.Target!.Value, new(true) { Processes = items });

    private DashboardCommand? Press(char key) => new HotkeyController(new NoKeys()).Handle(new(key, (ConsoleKey)0, false, false, false), snapshot, view);
    private DashboardCommand? Press(ConsoleKey key) => new HotkeyController(new NoKeys()).Handle(new('\0', key, false, false, false), snapshot, view);

    private string Frame(int width, int height)
    {
        var console = new TestConsole().Width(width).Height(height);
        console.Write(DashboardView.Render(snapshot, view, width, height, Now));
        Assert.All(console.Lines, line => Assert.True(Spectre.Console.Rendering.Segment.CellCount([new(line)]) <= width));
        return console.Output;
    }

    private static JobProcess Process(int id, int depth, string name, string? command = null, double? cpu = null, long memory = 1024) =>
        new(new(id, id), depth, name, command, cpu, memory, Now.AddSeconds(-90));

    private static DashboardSnapshot Snapshot(Guid job) => new()
    {
        CapturedAt = Now, StartedAt = Now, Version = "1", ProcessId = 1,
        Runners = [new() { RunnerId = "pc", Name = "pc", Target = "octo/api", Status = RunnerStatus.Busy, ChangedAt = Now, CpuPercent = 41, MemoryBytes = 1_610_612_736,
            CurrentJob = new() { Id = job, RunnerId = "pc", JobName = "build", StartedAt = Now } }],
    };

    private sealed class NoKeys : IKeyReader
    {
        public bool TryReadKey(out ConsoleKeyInfo key) { key = default; return false; }
    }
}
