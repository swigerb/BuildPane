using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using BuildPane.Cli.Dashboard;
using BuildPane.Cli.Machines;
using BuildPane.Core.Models;
using Spectre.Console;
using Spectre.Console.Testing;

namespace BuildPane.Tests.Cli;

public sealed class DashboardImageTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 23, 20, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Dashboard_documentation_images_render_from_real_frames()
    {
        string? destination = Environment.GetEnvironmentVariable("BUILDPANE_DOC_IMAGES");
        foreach (bool history in new[] { false, true })
        {
            var state = new DashboardViewState { Mode = DashboardMode.Local };
            DashboardSnapshot snapshot = Snapshot(history);
            Assert.Equal(snapshot.Totals.Repositories.Sum(repository => repository.BillableMinutesSaved), snapshot.Totals.BillableMinutesSaved);
            Assert.Equal(snapshot.Totals.Repositories.Sum(repository => repository.LinuxEquivalentMinutesSaved), snapshot.Totals.LinuxEquivalentMinutesSaved);
            Assert.Equal(decimal.Truncate(snapshot.Totals.LinuxEquivalentMinutesSaved), snapshot.Totals.LinuxEquivalentMinutesSaved);
            if (history)
            {
                state.ToggleHistory();
                state.MoveHistory(snapshot, 2);
            }
            else state.CycleRunner(snapshot);
            for (int index = 0; index < 15; index++)
            {
                string[] messages = ["Listening for Jobs", "Connected to GitHub", "Running job: build", "Checking out octo/api",
                    "Restoring .NET dependencies", "Cache hit: nuget", "Run tests", "Starting test runner",
                    "Passed: 42 tests", "Warning: flaky network test retried", "Collecting test results", "Waiting for final step",
                    "Runner heartbeat received", "Job still running", "Waiting for final step"];
                if (history && index == 11) messages[index] = "Error: integration test timed out";
                LogSeverity severity = index == 6 ? LogSeverity.Notice : index == 9 ? LogSeverity.Warning
                    : history && index == 11 ? LogSeverity.Error : LogSeverity.Info;
                state.Logs.Add(new(index, Now.AddSeconds(index - 15), index is 1 or 12 ? "windows-01" : "linux-01",
                    index == 6 ? LogSource.Step : LogSource.Stdout, severity, messages[index]));
            }
            var console = new TestConsole().Width(120).Height(34).SupportsAnsi(true).SupportsUnicode(true).Colors(ColorSystem.TrueColor).EmitAnsiSequences();
            console.Write(DashboardView.Render(snapshot, state, 120, 34, Now));
            string svg = Svg(console.Output, history ? "BuildPane history and statistics" : "BuildPane live job dashboard");
            Assert.Contains(history ? "History &amp; Stats" : "Run tests", svg);
            Assert.Contains("BuildPane", svg);
            Assert.Contains("#39c5cf", svg);
            Assert.Contains("#3fb950", svg);
            Assert.Contains("[runner update]", svg);
            Assert.Contains("[step]", svg);
            Assert.Contains("[WARN]", svg);
            Assert.Contains("125 min, $0.72 saved", svg);
            if (history)
            {
                Assert.Contains("octo/web  test", svg);
                Assert.Contains(">✖ octo/web  test", Regex.Replace(console.Output, @"\x1b\[[0-9;]*m", ""));
                Assert.Contains("[ERR]", svg);
                Assert.Contains("Billable 60 min  Est. saved 125 min, $0.72", svg);
            }
            else
            {
                Assert.Contains("linux-01", svg);
                Assert.Contains("windows-01", svg);
                Assert.Contains("macos-01", svg);
                Assert.Contains("Steps (4/8)", svg);
                Assert.Contains("~02:00 avg", svg);
                Assert.Contains("246 GiB free", svg);
                Assert.Contains("_work: 18 GiB", svg);
            }
            Assert.DoesNotContain("~", svg.Replace("~02:00", "", StringComparison.Ordinal));
            if (!history) Assert.Contains("+2 more", svg);
            Assert.DoesNotContain("\u001b", svg);
            Assert.Equal("svg", XDocument.Parse(svg).Root!.Name.LocalName);
            if (destination is not null)
            {
                Directory.CreateDirectory(destination);
                File.WriteAllText(Path.Combine(destination, history ? "dashboard-history.svg" : "dashboard-running.svg"), svg);
            }
        }
    }

    [Theory]
    [InlineData(DashboardTab.Runners)]
    [InlineData(DashboardTab.Builds)]
    [InlineData(DashboardTab.Machines)]
    public void Tab_documentation_images_render_from_real_frames(DashboardTab tab)
    {
        DashboardSnapshot snapshot = Snapshot(false);
        snapshot = snapshot with { Runners = [snapshot.Runners[0] with { CpuPercent = 38, MemoryBytes = 2_300L * 1024 * 1024 }, .. snapshot.Runners.Skip(1)] };
        var state = new DashboardViewState { Mode = DashboardMode.Attached };
        state.Machines.Items = Machines(snapshot);
        state.Builds.Update(Builds());
        for (int index = 0; index < 12; index++)
            state.Logs.Add(new(index, Now.AddSeconds(index - 12), "linux-01", index == 3 ? LogSource.Step : LogSource.Stdout, index == 3 ? LogSeverity.Notice : LogSeverity.Info,
                index == 3 ? "Run tests" : $"Passed: {index * 7 + 3} tests"));
        state.SelectTab(tab);
        if (tab == DashboardTab.Machines) state.Machines.Move(1);
        if (tab == DashboardTab.Runners) state.SyncRunners(state.Visible(snapshot));
        var console = new TestConsole().Width(120).Height(34).SupportsAnsi(true).SupportsUnicode(true).Colors(ColorSystem.TrueColor).EmitAnsiSequences();
        console.Write(DashboardView.Render(snapshot, state, 120, 34, Now));
        string svg = Svg(console.Output, $"BuildPane {tab.ToString().ToLowerInvariant()} tab");
        Assert.Contains($"[{(int)tab + 1} {tab}", svg);
        foreach (string text in tab switch
        {
            DashboardTab.Runners => new[] { "ubuntu/api-1", "build-server/web-1", "38%" },
            DashboardTab.Builds => ["octo/web", "CI #128", "Nightly #57"],
            _ => ["WSL Ubuntu", "build-server", "Unreachable", "this computer"],
        }) Assert.Contains(text, svg);
        Assert.DoesNotContain("\u001b", svg);
        Assert.Equal("svg", XDocument.Parse(svg).Root!.Name.LocalName);
        if (Environment.GetEnvironmentVariable("BUILDPANE_DOC_IMAGES") is { } destination)
        {
            Directory.CreateDirectory(destination);
            File.WriteAllText(Path.Combine(destination, $"dashboard-{tab.ToString().ToLowerInvariant()}.svg"), svg);
        }
    }

    private static MachineState[] Machines(DashboardSnapshot local)
    {
        RunnerState Runner(string id, string target, RunnerStatus status, string? job = null) => new()
        {
            RunnerId = id, Name = id, Target = target, Status = status, ChangedAt = Now.AddHours(-1), Labels = ["linux"], RunnerVersion = "2.340.0",
            CpuPercent = job is null ? null : 71, MemoryBytes = job is null ? null : 3_400L * 1024 * 1024,
            CurrentJob = job is null ? null : new() { Id = Guid.NewGuid(), RunnerId = id, JobName = job, Repository = target, StartedAt = Now.AddSeconds(-94) },
        };
        DashboardSnapshot Remote(double cpu, int memory, params RunnerState[] runners) => local with
        {
            Runners = runners, Alerts = [], Host = new() { SampledAt = Now, CpuPercent = cpu, MemoryUsedBytes = memory, MemoryTotalBytes = 100 },
        };
        return [
            new(new() { Name = "ubuntu", Wsl = "Ubuntu" }, MachineStatus.Connected, Remote(74, 41, Runner("api-1", "octo/api", RunnerStatus.Busy, "integration"), Runner("api-2", "octo/api", RunnerStatus.Listening))),
            new(new() { Name = "build-server", Ssh = "build@build-server" }, MachineStatus.Connected, Remote(3, 22, Runner("web-1", "octo/web", RunnerStatus.Listening), Runner("tools-1", "octo/tools", RunnerStatus.Paused))),
            new(new() { Name = "old-laptop", Ssh = "old-laptop" }, MachineStatus.Unreachable, Message: "ssh: connect to host old-laptop port 22: Connection timed out", LastSeen: Now.AddDays(-2), NextTry: Now.AddSeconds(80)),
        ];
    }

    private static BuildsSnapshot Builds()
    {
        WorkflowRun Run(string repository, string workflow, long number, BuildState state, int minutesAgo, int minutes, string branch, string title) => new()
        {
            Id = number, Repository = GitHubRepository.TryParse(repository, out GitHubRepository? parsed) ? parsed : throw new ArgumentException(repository), State = state, Workflow = workflow, RunNumber = number, Branch = branch, Title = title, Event = "push", Actor = "octocat",
            CreatedAt = Now.AddMinutes(-minutesAgo), StartedAt = state == BuildState.Queued ? null : Now.AddMinutes(-minutesAgo),
            CompletedAt = state is BuildState.Queued or BuildState.Running ? null : Now.AddMinutes(minutes - minutesAgo),
        };
        return new()
        {
            Loaded = true, RepositoryCount = 3, UpdatedAt = Now,
            Runs = [
                Run("octo/api", "CI", 128, BuildState.Running, 2, 0, "main", "Cache the token for an hour"),
                Run("octo/web", "CI", 342, BuildState.Queued, 1, 0, "feature/search", "Add search to the header"),
                Run("octo/web", "CI", 341, BuildState.Failed, 40, 3, "feature/search", "Add search to the header"),
                Run("octo/api", "CI", 127, BuildState.Succeeded, 62, 2, "main", "Validate the request size"),
                Run("octo/tools", "Release", 19, BuildState.Succeeded, 120, 4, "v2.4.0", "Release 2.4.0"),
                Run("octo/tools", "CI", 88, BuildState.Canceled, 180, 1, "main", "Update dependencies"),
                Run("octo/api", "Nightly", 57, BuildState.Succeeded, 840, 21, "main", "Nightly"),
            ],
        };
    }

    private static DashboardSnapshot Snapshot(bool history)
    {
        var runner = new RunnerState { RunnerId = "linux-01", Name = "linux-01", Target = "octo/api", Status = RunnerStatus.Listening,
            ChangedAt = Now.AddHours(-2), Labels = ["self-hosted", "linux"], RunnerVersion = "2.339.1" };
        var job = new JobExecution { Id = Guid.Parse("11111111-1111-1111-1111-111111111111"), RunnerId = runner.RunnerId,
            JobName = "build", Repository = "octo/api", Workflow = "CI", Branch = "main", CommitSha = "7e3b6a2f81", Actor = "octocat",
            RunNumber = 128, StartedAt = Now.AddMinutes(-2), Steps = [
                new(1, "Checkout", StepStatus.Succeeded, Now.AddSeconds(-115), Now.AddSeconds(-110)),
                new(2, "Restore dependencies", StepStatus.Succeeded, Now.AddSeconds(-108), Now.AddSeconds(-97)),
                new(3, "Build solution", StepStatus.Succeeded, Now.AddSeconds(-95), Now.AddSeconds(-72)),
                new(4, "Run tests", StepStatus.Running, Now.AddSeconds(-70)),
                new(5, "Upload reports", StepStatus.Skipped, Now.AddSeconds(-15)),
                new(6, "Publish artifacts", StepStatus.Skipped, Now.AddSeconds(-14)),
                new(7, "Publish summary", StepStatus.Skipped, Now.AddSeconds(-13)),
                new(8, "Clean workspace", StepStatus.Skipped, Now.AddSeconds(-12)),
            ] };
        JobExecution[] recent = [
            job with { Id = Guid.NewGuid(), JobName = "build", StartedAt = Now.AddMinutes(-16), CompletedAt = Now.AddMinutes(-14), Result = JobResult.Succeeded },
            job with { Id = Guid.NewGuid(), JobName = "lint", StartedAt = Now.AddMinutes(-28), CompletedAt = Now.AddMinutes(-27), Result = JobResult.Succeeded },
            job with { Id = Guid.NewGuid(), JobName = "test", Repository = "octo/web", StartedAt = Now.AddMinutes(-43), CompletedAt = Now.AddMinutes(-40), Result = JobResult.Failed },
            job with { Id = Guid.NewGuid(), JobName = "build", StartedAt = Now.AddMinutes(-62), CompletedAt = Now.AddMinutes(-60), Result = JobResult.Succeeded },
            job with { Id = Guid.NewGuid(), JobName = "release", StartedAt = Now.AddHours(-2), CompletedAt = Now.AddHours(-2).AddMinutes(3), Result = JobResult.Succeeded },
            job with { Id = Guid.NewGuid(), JobName = "lint", Repository = "octo/tools", StartedAt = Now.AddHours(-3), CompletedAt = Now.AddHours(-3).AddMinutes(1), Result = JobResult.Canceled },
        ];
        runner = history ? runner with { LastJob = recent[0] } : runner with { Status = RunnerStatus.Busy, CurrentJob = job with { AverageDuration = TimeSpan.FromMinutes(2) } };
        return new() { CapturedAt = Now, StartedAt = Now.AddHours(-3), Version = "1.2.3", ProcessId = 42, LatestRunnerVersion = "2.340.0",
            Runners = [runner, new() { RunnerId = "windows-01", Name = "windows-01", Target = "octo/web", Status = RunnerStatus.Listening,
                ChangedAt = Now.AddHours(-1), Labels = ["self-hosted", "windows"] },
                new() { RunnerId = "macos-01", Name = "macos-01", Target = "octo/tools", Status = RunnerStatus.Recycling,
                    ChangedAt = Now.AddMinutes(-1), Labels = ["self-hosted", "macos"] }],
            Host = new() { SampledAt = Now, CpuPercent = 64, MemoryUsedBytes = 10L * 1024 * 1024 * 1024, MemoryTotalBytes = 16L * 1024 * 1024 * 1024,
                Disks = [new("_work", 246L * 1024 * 1024 * 1024, 512L * 1024 * 1024 * 1024, false) { WorkBytes = 18L * 1024 * 1024 * 1024 }] },
            RecentRuns = recent, Totals = new() { TotalRuns = 48, Succeeded = 44, Failed = 3, Other = 1, AverageDuration = TimeSpan.FromMinutes(2),
                TotalDuration = TimeSpan.FromMinutes(96), BillableMinutesSaved = 60, LinuxEquivalentMinutesSaved = 125, DollarsSaved = 0.72m,
                Repositories = [new("octo/api", 30, 28, 2, TimeSpan.FromMinutes(2), 35) { TotalDuration = TimeSpan.FromMinutes(60), BillableMinutesSaved = 35, DollarsSaved = 0.21m },
                    new("octo/web", 12, 11, 1, TimeSpan.FromMinutes(3), 40) { TotalDuration = TimeSpan.FromMinutes(30), BillableMinutesSaved = 20, DollarsSaved = 0.20m },
                    new("octo/tools", 6, 5, 0, TimeSpan.FromMinutes(1), 50) { TotalDuration = TimeSpan.FromMinutes(6), BillableMinutesSaved = 5, DollarsSaved = 0.31m }] } };
    }

    private static string Svg(string ansi, string title)
    {
        const int cell = 9, lineHeight = 20, padding = 16;
        var output = new StringBuilder();
        output.Append(CultureInfo.InvariantCulture, $"<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"{120 * cell + padding * 2}\" height=\"{34 * lineHeight + padding * 2}\" viewBox=\"0 0 {120 * cell + padding * 2} {34 * lineHeight + padding * 2}\" role=\"img\"><title>{title}</title><rect width=\"100%\" height=\"100%\" rx=\"10\" fill=\"#0d1117\"/><g font-family=\"Cascadia Mono,Consolas,DejaVu Sans Mono,monospace\" font-size=\"14\">");
        string color = "#c9d1d9";
        bool bold = false;
        int row = 0, column = 0;
        foreach (Match token in Regex.Matches(ansi, @"\x1b\[([0-9;]*)m|([^\x1b\r\n]+)|(\r?\n)"))
        {
            if (token.Groups[3].Success) { row++; column = 0; continue; }
            if (token.Groups[1].Success)
            {
                string[] parts = token.Groups[1].Value.Split(';');
                for (int i = 0; i < parts.Length; i++)
                {
                    if (parts[i] is "" or "0") { color = "#c9d1d9"; bold = false; }
                    else if (parts[i] == "1") bold = true;
                    else if (parts[i] == "22") bold = false;
                    else if (parts[i] == "39") color = "#c9d1d9";
                    else if (parts[i] == "38" && i + 2 < parts.Length && parts[i + 1] == "5")
                    {
                        int index = int.Parse(parts[i + 2], CultureInfo.InvariantCulture);
                        if (index < 16)
                        {
                            string[] palette = ["#000000", "#800000", "#3fb950", "#808000", "#000080", "#800080", "#008080", "#c0c0c0",
                                "#8b949e", "#f85149", "#3fb950", "#d29922", "#0000ff", "#ff00ff", "#39c5cf", "#ffffff"];
                            color = palette[index];
                        }
                        else if (index < 232)
                        {
                            int value = index - 16, red = value / 36, green = value / 6 % 6, blue = value % 6;
                            color = $"#{(red == 0 ? 0 : 55 + red * 40):x2}{(green == 0 ? 0 : 55 + green * 40):x2}{(blue == 0 ? 0 : 55 + blue * 40):x2}";
                        }
                        else { int gray = 8 + (index - 232) * 10; color = $"#{gray:x2}{gray:x2}{gray:x2}"; }
                        i += 2;
                    }
                    else if (parts[i] is "38" && i + 4 < parts.Length && parts[i + 1] == "2")
                    {
                        color = $"#{int.Parse(parts[i + 2], CultureInfo.InvariantCulture):x2}{int.Parse(parts[i + 3], CultureInfo.InvariantCulture):x2}{int.Parse(parts[i + 4], CultureInfo.InvariantCulture):x2}";
                        i += 4;
                    }
                }
                continue;
            }
            string text = token.Groups[2].Value;
            int start = column;
            var enumerator = StringInfo.GetTextElementEnumerator(text);
            while (enumerator.MoveNext())
            {
                string value = enumerator.GetTextElement();
                if (value == "\t") column = (column / 4 + 1) * 4;
                else column += new Spectre.Console.Rendering.Segment(value).CellCount();
            }
            color = color switch
            {
                "#00ffff" => "#39c5cf",
                "#008000" or "#00ff00" => "#3fb950",
                "#ffff00" => "#d29922",
                "#ff0000" => "#f85149",
                "#808080" => "#8b949e",
                _ => color
            };
            if (!string.IsNullOrWhiteSpace(text))
                output.Append(CultureInfo.InvariantCulture, $"<text x=\"{padding + start * cell}\" y=\"{padding + row * lineHeight + 15}\" textLength=\"{(column - start) * cell}\" lengthAdjust=\"spacingAndGlyphs\" fill=\"{color}\"{(bold ? " font-weight=\"bold\"" : "")} xml:space=\"preserve\">{System.Security.SecurityElement.Escape(text)}</text>");
        }
        return output.Append("</g></svg>").ToString();
    }
}
