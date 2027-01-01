using BuildPane.Cli.Dashboard;
using BuildPane.Core.Abstractions;
using BuildPane.Core.Models;
using Spectre.Console.Testing;

namespace BuildPane.Tests.Cli;

public sealed class JobLogViewTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 28, 12, 0, 0, TimeSpan.Zero);
    private readonly DashboardViewState view = new();
    private readonly HotkeyController keys = new(new NoKeys());
    private readonly JobExecution job = new() { Id = Guid.NewGuid(), RunnerId = "pc", JobName = "build", StartedAt = Now, CompletedAt = Now.AddMinutes(3), Result = JobResult.Succeeded, RunId = 7 };
    private readonly DashboardSnapshot snapshot;

    public JobLogViewTests()
    {
        snapshot = new() { Runners = [new() { RunnerId = "pc", Name = "pc", Target = "o/r", Status = RunnerStatus.Listening, ChangedAt = Now }], CapturedAt = Now, StartedAt = Now, Version = "1", ProcessId = 1, RecentRuns = [job] };
        view.SelectTab(DashboardTab.History);
        Press(ConsoleKey.Enter);
        view.SetHistoryDetail(job.Id, job);
    }

    private sealed class NoKeys : IKeyReader { public bool TryReadKey(out ConsoleKeyInfo key) { key = default; return false; } }

    private void Press(ConsoleKey key, char text = '\0') => Assert.Null(keys.Handle(new(text, key, false, false, false), snapshot, view));
    private void Type(string text) { foreach (char letter in text) Press(default, letter); }

    private string Frame(int width = 100, int height = 24)
    {
        using var console = new TestConsole();
        console.Profile.Width = width;
        console.Profile.Height = height;
        console.Write(DashboardView.Render(snapshot, view, width, height, Now));
        return console.Output;
    }

    private void Open(int count)
    {
        Type("l");
        Assert.Equal(job.Id, Assert.Single(keys.LogRequests).Id);
        Assert.Contains("Reading the log", Frame());
        view.JobLog.Set(job.Id, [.. Enumerable.Range(1, count).Select(number => new JobLogLine(number, Now, number % 40 == 0 ? $"##[error]broken {number}" : $"line {number}"))], null);
    }

    [Fact]
    public void The_full_log_scrolls_and_goes_back_to_the_details()
    {
        Open(500);
        string frame = Frame();
        Assert.Contains("Log of build", frame);
        Assert.Matches(@"line 1\s", frame);
        Assert.Contains("/500", frame);
        Press(ConsoleKey.End);
        Assert.Contains("line 499", Frame());
        Press(ConsoleKey.DownArrow);
        Press(ConsoleKey.PageUp);
        Assert.DoesNotContain("line 499", Frame());
        Press(ConsoleKey.Home);
        Assert.Matches(@"line 1\s", Frame());
        Press(ConsoleKey.RightArrow);
        Assert.DoesNotMatch(@"line 1\s", Frame());
        Press(ConsoleKey.LeftArrow);
        Press(ConsoleKey.Escape);
        Assert.Contains("Run details", Frame());
        Press(ConsoleKey.Escape);
        Assert.Null(view.HistorySelection);
    }

    [Fact]
    public void Search_finds_lines_and_takes_letters_as_text()
    {
        Open(500);
        Frame();
        // q would quit, x rerun and 2 change the tab.
        Type("/qx2");
        Assert.False(keys.QuitRequested);
        Assert.Contains("Search: qx2_", Frame());
        for (int press = 0; press < 5; press++) Press(ConsoleKey.Backspace, '\b');
        Type("BROKEN");
        Press(ConsoleKey.Enter, '\r');
        Assert.Equal(39, view.JobLog.Found);
        Assert.Contains("broken 40", Frame());
        Type("n");
        Assert.Equal(79, view.JobLog.Found);
        Type("NN");
        Assert.Equal(479, view.JobLog.Found);
        Assert.Contains("Continued at the end", Frame());
        Type("n");
        Assert.Equal(39, view.JobLog.Found);
        Assert.Contains("Continued at the top", Frame());
        Type("/nothing");
        Press(ConsoleKey.Enter, '\r');
        Assert.Contains("No line contains 'nothing'", Frame());
        Type("/x");
        Press(ConsoleKey.Escape);
        Press(ConsoleKey.Escape);
        Assert.NotNull(view.JobLog.Title);
        Assert.Null(view.JobLog.Search);
        Press(ConsoleKey.Escape);
        Assert.Null(view.JobLog.Title);
    }

    [Fact]
    public void Runner_keys_do_nothing_and_a_late_answer_is_ignored()
    {
        Open(5);
        Type("rdcxt");
        Assert.Empty(keys.RerunRequests);
        Assert.False(view.HistoryConfirm);
        Type("?");
        Assert.Contains("Keyboard shortcuts", Frame());
        Type("rdcxyt");
        Assert.Empty(keys.RerunRequests);
        Assert.Contains("Keyboard shortcuts", Frame());
        Press(ConsoleKey.Escape);
        Assert.Contains("Log of build", Frame());
        Type("l");
        view.JobLog.Set(job.Id, [], null);
        Assert.Null(view.JobLog.Lines);
        Type("q");
        Assert.True(keys.QuitRequested);
    }

    [Fact]
    public void Errors_are_found_and_the_log_of_a_failed_job_opens_at_the_first()
    {
        Open(500);
        Type("e");
        Assert.Equal(39, view.JobLog.Found);
        Type("eeE");
        Assert.Equal(79, view.JobLog.Found);
        view.JobLog.Open(job with { Result = JobResult.Failed });
        view.JobLog.Set(job.Id, [.. Enumerable.Range(1, 500).Select(number => new JobLogLine(number, Now, number == 300 ? "##[error]Process completed with exit code 1." : "x"))], null);
        string frame = Frame();
        Assert.Contains("exit code 1", frame);
        Assert.Contains("The first error.", frame);
        Press(ConsoleKey.Home);
        Assert.Contains("1-", Frame());
        view.JobLog.Set(job.Id, [new(1, Now, "fine")], null);
        Type("e");
        Assert.Contains("no errors", Frame());
    }

    [Fact]
    public void Help_over_the_details_hides_no_question()
    {
        Type("?x");
        Assert.False(view.HelpOpen);
        Assert.False(view.HistoryConfirm);
        Type("xy");
        Assert.Single(keys.RerunRequests);
    }

    [Fact]
    public void Any_size_renders()
    {
        Open(3);
        view.JobLog.Set(job.Id, [new(1, Now, "a [red] \u6f22\ud83d\ude00 \u001b[31m"), new(2, null, "left out"), new(3, Now, "")], null);
        Press(ConsoleKey.RightArrow);
        for (int width = 1; width <= 90; width += 3)
            for (int height = 1; height <= 30; height++) Frame(width, height);
    }
}
