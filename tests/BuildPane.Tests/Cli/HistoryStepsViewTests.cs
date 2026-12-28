using BuildPane.Cli.Dashboard;
using BuildPane.Core.Models;
using Spectre.Console.Testing;

namespace BuildPane.Tests.Cli;

public sealed class HistoryStepsViewTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 28, 12, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(80, 24)]
    [InlineData(160, 45)]
    public void Run_details_show_steps_with_their_average(int width, int height)
    {
        string frame = Frame(Open(Job(JobResult.Succeeded)), width, height);
        Assert.Contains("Slower than usual: compile", frame);
        Assert.Contains("AVERAGE", frame);
        Assert.Matches(@"compile .*01:30 +00:30", frame);
        Assert.Matches(@"sign \[x\] .*- +-", frame);
        Assert.DoesNotContain("No log excerpt", frame);
        Assert.Contains("Steps were not recorded", Frame(Open(Job(JobResult.Succeeded) with { Steps = [] }), width, height));
    }

    [Fact]
    public void A_failure_shows_its_log_first_and_the_steps_can_be_scrolled_to()
    {
        JobExecution job = Job(JobResult.Failed) with { LogExcerpt = string.Join('\n', Enumerable.Range(1, 40).Select(line => "log line " + line)) };
        (DashboardSnapshot snapshot, DashboardViewState view) = Open(job);
        Assert.Contains("log line 1", Frame((snapshot, view), 80, 24));
        for (int press = 0; press < 100; press++) view.MoveHistory(snapshot, 1);
        Assert.Contains("sign [x]", Frame((snapshot, view), 80, 24));
    }

    [Fact]
    public void Any_size_renders()
    {
        JobExecution job = Job(JobResult.Failed) with { Steps = [.. Enumerable.Range(1, 60).Select(number => new JobStep(number, new string('漢', number), StepStatus.Unknown, Now) { Average = TimeSpan.FromDays(3), Slower = true })] };
        var open = Open(job);
        for (int width = 1; width <= 90; width += 4)
            for (int height = 1; height <= 30; height++) Frame(open, width, height);
    }

    private static JobExecution Job(JobResult result) => new()
    {
        Id = Guid.NewGuid(), RunnerId = "pc", JobName = "build", StartedAt = Now, CompletedAt = Now.AddMinutes(3), Result = result, RunId = 7,
        Steps = [new(1, "compile", StepStatus.Succeeded, Now, Now.AddSeconds(90)) { Average = TimeSpan.FromSeconds(30), Slower = true }, new(2, "sign [x]", StepStatus.Skipped, Now, Now)],
    };

    private static (DashboardSnapshot, DashboardViewState) Open(JobExecution job)
    {
        var snapshot = new DashboardSnapshot { CapturedAt = Now, StartedAt = Now, Version = "1", ProcessId = 1, RecentRuns = [job with { Steps = [], LogExcerpt = null }] };
        var view = new DashboardViewState();
        view.SelectTab(DashboardTab.History);
        view.SelectHistory(snapshot);
        view.SetHistoryDetail(job.Id, job);
        return (snapshot, view);
    }

    private static string Frame((DashboardSnapshot Snapshot, DashboardViewState View) open, int width, int height)
    {
        var console = new TestConsole().Width(width).Height(height);
        console.Write(DashboardView.Render(open.Snapshot, open.View, width, height, Now));
        Assert.All(console.Lines, line => Assert.True(Spectre.Console.Rendering.Segment.CellCount([new(line)]) <= width));
        return console.Output;
    }
}
