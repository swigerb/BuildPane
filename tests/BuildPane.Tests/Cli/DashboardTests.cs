using System.Globalization;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using BuildPane.Cli.Commands;
using BuildPane.Cli.Composition;
using BuildPane.Cli.Dashboard;
using BuildPane.Cli.Dashboard.Panes;
using BuildPane.Core.Abstractions;
using BuildPane.Core.Models;
using BuildPane.Core.Redaction;
using Microsoft.Extensions.Time.Testing;
using Spectre.Console;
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
            PopulateLogs(view);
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
            if (scenario is "idle" or "building" or "multi" or "long")
            {
                Assert.Contains("warning [bold]not markup[/] red", output);
            }
            if (scenario == "failed")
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
                Assert.Contains("Run tests", output);
            }
            if (width == 60 && scenario == "building")
            {
                Assert.Contains("octocat", output);
            }
            if (scenario == "failed")
            {
                Assert.Contains("[PAUSED 0/3]", output);
                Assert.Contains("WARN/ERR", output);
            }
            if (scenario == "building" && width is 80 or 160)
            {
                int minimum = width == 80 ? 5 : 15;
                Assert.True(lines.Count(line => line.Contains("20:00:00", StringComparison.Ordinal)) >= minimum);
                Assert.Contains("Run tests", output);
                Assert.DoesNotContain(" 00:00 ", output);
                if (width == 80)
                {
                    Assert.Contains("+4 more", output);
                }
                else
                {
                    Assert.Contains("Checkout", output);
                    Assert.Contains("Publish artifacts", output);
                }
            }
        }
    }

    [Fact]
    public void Panels_and_gauges_fall_back_to_ascii_when_unicode_is_unavailable()
    {
        DashboardSnapshot snapshot = Snapshot("building");
        var view = new DashboardViewState();
        PopulateLogs(view);
        var console = new TestConsole().Width(160).Height(45).SupportsUnicode(false);
        console.Write(DashboardView.Render(snapshot, view, 160, 45, Now));
        string output = console.Output;
        Assert.Contains("+", output);
        Assert.Contains("###", output);
        Assert.DoesNotContain("╭", output);
        Assert.DoesNotContain("█", output);
        // Help lines, trends, a log and a form have symbols of their own.
        snapshot = snapshot with { Totals = snapshot.Totals with { SlowerJobs = [new("octo/api", "CI", "test", TimeSpan.FromSeconds(100), TimeSpan.FromSeconds(150))] } };
        foreach (int step in Enumerable.Range(0, 7))
        {
            if (step < 5) view.SelectTab((DashboardTab)step);
            if (step == 5)
            {
                view.SelectTab(DashboardTab.History);
                view.JobLog.Open(snapshot.Runners[0].CurrentJob!);
            }
            if (step == 6)
            {
                view.SelectTab(DashboardTab.Builds);
                view.Builds.Start.Open([GitHubRepository.TryParse("octo/api", out GitHubRepository? repository) ? repository : throw new InvalidOperationException()], null);
            }
            var ascii = new TestConsole().Width(160).Height(45).SupportsUnicode(false);
            ascii.Write(DashboardView.Render(snapshot, view, 160, 45, Now));
            Assert.All(ascii.Output, symbol => Assert.True(symbol < 127, $"{step}: {symbol}"));
            Assert.All(ascii.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries), line => Assert.True(line.TrimEnd('\r').Length <= 160));
        }
    }

    [Theory]
    [InlineData(60)]
    [InlineData(80)]
    [InlineData(100)]
    [InlineData(160)]
    public void Header_keeps_brand_mode_status_and_fleet_or_resources_in_two_rows(int width)
    {
        DashboardSnapshot snapshot = Snapshot("multi");
        foreach (DashboardMode mode in Enum.GetValues<DashboardMode>())
        {
            var view = new DashboardViewState { Mode = mode };
            string[] lines = Frame(snapshot, view, width, 24).Split('\n');
            Assert.Contains("BuildPane v1.2.3", lines[0]);
            Assert.Contains("Building", lines[0]);
            Assert.Contains(mode == DashboardMode.Local ? "Local" : "Attached to Daemon", lines[0]);
            if (width < 100) Assert.Contains("CPU 91%", lines[1]);
            else Assert.Contains("Runners: 3", lines[1]);
            Assert.Contains("[1 Overview]", lines[2]);
            Assert.Contains("Active Job", lines[3]);
            Assert.All(lines, line => Assert.True(new Segment(line).CellCount() <= width));
        }
    }

    [Theory]
    [InlineData(60)]
    [InlineData(80)]
    [InlineData(100)]
    [InlineData(160)]
    public void Runner_update_is_literal_subtle_and_only_shown_for_known_outdated_versions(int width)
    {
        DashboardSnapshot snapshot = Snapshot("multi");
        RunnerState runner = snapshot.Runners[0] with { RunnerVersion = "2.330.0" };
        snapshot = snapshot with { Runners = [runner, snapshot.Runners[1], snapshot.Runners[2]] };
        Assert.DoesNotContain("[runner update]", Frame(snapshot, new(), width, 24));
        foreach (string latest in new[] { "2.330.0", "2.329.1", "invalid" })
            Assert.DoesNotContain("[runner update]", Frame(snapshot with { LatestRunnerVersion = latest }, new(), width, 24));
        Assert.DoesNotContain("[runner update]", Frame(snapshot with { Runners = [runner with { RunnerVersion = null }], LatestRunnerVersion = "2.331.0" }, new(), width, 24));
        snapshot = snapshot with { LatestRunnerVersion = "2.331.0" };
        string[] lines = Frame(snapshot, new(), width, 24).Split('\n');
        Assert.Contains("[runner update]", lines[width < 100 ? 2 : 1]);
        if (width < 100) Assert.Contains("CPU 91%", lines[1]);
        else Assert.Contains("Runners: 3", lines[1]);
        var view = new DashboardViewState();
        view.SetNotice("NOTICE-75");
        lines = Frame(snapshot, view, width, 24).Split('\n');
        Assert.Contains("NOTICE-75", lines[2]);
        Assert.Contains("[runner update]", lines[width < 100 ? 2 : 1]);
        Assert.All(lines, line => Assert.True(new Segment(line).CellCount() <= width));
        Assert.DoesNotContain("[runner update]", Frame(snapshot with { Runners = [] }, new(), width, 24));
    }

    [Theory]
    [InlineData(10, 4)]
    [InlineData(80, 24)]
    [InlineData(160, 45)]
    public void A_paused_runner_that_becomes_too_old_is_in_the_header_and_on_its_details(int width, int height)
    {
        DashboardSnapshot snapshot = Snapshot("multi");
        RunnerState paused = snapshot.Runners[0] with { Status = RunnerStatus.Paused, CurrentJob = null };
        snapshot = snapshot with { Runners = [paused, .. snapshot.Runners.Skip(1)], Alerts = [], RunnerSupport = [new(paused.RunnerId, "2.329.0", Now.AddDays(2))] };
        foreach (DashboardTab tab in new[] { DashboardTab.Overview, DashboardTab.Runners })
        {
            var view = new DashboardViewState();
            view.SelectTab(tab);
            string[] lines = Frame(snapshot, view, width, height).Split('\n');
            Assert.All(lines, line => Assert.True(new Segment(line).CellCount() <= width));
            if (width < 80) continue;
            Assert.Contains($"Run 'buildpane runner update {paused.RunnerId}' before", lines[2]);
            if (tab == DashboardTab.Runners) Assert.Equal(2, lines.Count(line => line.Contains("buildpane runner update", StringComparison.Ordinal)));
            Assert.DoesNotContain("runner update", Frame(snapshot with { RunnerSupport = [new(paused.RunnerId, "2.329.0", Now.AddDays(8))] }, view, width, height));
        }
    }

    [Theory]
    [InlineData(60, 20)]
    [InlineData(80, 24)]
    [InlineData(160, 45)]
    public void Header_prioritizes_long_notices_and_keeps_fleet_counts_with_host_metrics(int width, int height)
    {
        DashboardSnapshot snapshot = Snapshot("multi");
        RunnerState runner = snapshot.Runners[0] with { RunnerVersion = "2.330.0" };
        snapshot = snapshot with { Runners = [runner, snapshot.Runners[1], snapshot.Runners[2]], LatestRunnerVersion = "2.331.0",
            StartedAt = Now.AddHours(-3).AddMinutes(-12), Totals = snapshot.Totals with { LinuxEquivalentMinutesSaved = 412 } };
        var view = new DashboardViewState();
        const string notice = "Restart could not be requested: the runner buildpane-workstation is unavailable";
        view.SetNotice(notice);
        string[] lines = Frame(snapshot, view, width, height).Split('\n');
        if (width < 100) Assert.Contains("CPU 91%", lines[1]);
        if (width == 80)
        {
            Assert.Contains("3: 1 listening 1 building 1 offline", lines[1]);
            Assert.Contains(notice, lines[2]);
            Assert.DoesNotContain("[runner update]", lines[2]);
            Assert.Contains("412 min", lines[0]);
        }
        else if (width == 60)
        {
            Assert.Contains("3: 1l 1b 1o", lines[1]);
            Assert.Contains("412 min", lines[0]);
            Assert.DoesNotContain("3h 412m", lines[0]);
        }
        else
        {
            Assert.Contains("Runners: 3", lines[1]);
            Assert.Contains(notice, lines[2]);
        }
        Assert.All(lines, line => Assert.True(new Segment(line).CellCount() <= width));
    }

    [Theory]
    [InlineData(75)]
    [InlineData(80)]
    [InlineData(99)]
    [InlineData(100)]
    [InlineData(160)]
    public void Fleet_counts_switch_to_short_form_when_all_states_do_not_fit(int width)
    {
        DashboardSnapshot snapshot = Snapshot("multi");
        RunnerState runner = snapshot.Runners[0];
        RunnerStatus[] statuses = [RunnerStatus.Listening, RunnerStatus.Busy, RunnerStatus.Recycling, RunnerStatus.Faulted, RunnerStatus.Paused, RunnerStatus.Updating];
        snapshot = snapshot with { Runners = statuses.Select((status, index) => runner with { RunnerId = index.ToString(CultureInfo.InvariantCulture), Status = status, RunnerVersion = "2.330.0" }).ToArray(),
            LatestRunnerVersion = "2.340.0" };
        string[] lines = Frame(snapshot, new(), width, 24).Split('\n');
        if (width < 100)
        {
            Assert.Contains("6: 1l 1b 1r 1o 1p 1t", lines[1]);
            Assert.DoesNotContain("~", lines[1]);
        }
        else
        {
            Assert.Contains(width == 100 ? "1l" : "1 listening", lines[1]);
            Assert.Contains(width == 100 ? "1o" : "1 offline", lines[1]);
            Assert.Contains(width == 100 ? "1t" : "1 updating", lines[1]);
            Assert.Contains("[runner update]", lines[1]);
            Assert.DoesNotContain("~", lines[1]);
        }
        if (width < 100)
        {
            lines = Frame(snapshot with { Host = null }, new(), width, 24).Split('\n');
            Assert.Contains(width == 99 ? "1 listening 1 building 1 recycling 1 offline 1 paused 1 updating" : "1l 1b 1r 1o 1p 1t", lines[1]);
            Assert.DoesNotContain("~", lines[1]);
        }
        Assert.All(lines, line => Assert.True(new Segment(line).CellCount() <= width));
    }

    [Theory]
    [InlineData(60, 20)]
    [InlineData(80, 24)]
    [InlineData(160, 45)]
    public void Header_and_history_separate_runtime_billable_minutes_and_estimates(int width, int height)
    {
        DashboardSnapshot snapshot = Snapshot("history");
        snapshot = snapshot with { Totals = new()
        {
            TotalRuns = 4, Succeeded = 3, Failed = 1, TotalDuration = TimeSpan.FromSeconds(61),
            BillableMinutesSaved = 2, LinuxEquivalentMinutesSaved = 20,
            Repositories = [new("octo/api", 4, 3, 1, TimeSpan.FromSeconds(15), 20) { TotalDuration = TimeSpan.FromSeconds(61), BillableMinutesSaved = 2 }],
        } };
        var view = new DashboardViewState { Mode = DashboardMode.Attached };
        string[] header = Frame(snapshot, view, width, height).Split('\n');
        Assert.Contains(width == 60 ? "20 min" : "20 min saved", header[0]);
        if (width >= 80) Assert.Contains("Runtime 01:01", header[0]);
        else Assert.DoesNotContain("Runtime", header[0]);
        Assert.DoesNotContain("Uptime", header[0]);
        view.ToggleHistory();
        string output = Frame(snapshot, view, width, height);
        Assert.Contains("Runtime 01:01", output);
        Assert.Contains("Billable 2 min", output);
        Assert.Contains("Est. saved 20 min", output);
        Assert.Contains("Linux 1x", output);
        Assert.Contains("Windows 2x", output);
        Assert.Contains("macOS 10x", output);
        Assert.Contains("octo/api", output);
        Assert.Contains("3/4 passed", output);
        Assert.Contains("01:01", output);
        if (width == 160) Assert.Contains("public and skipped jobs count as 0", output);
        if (height >= 24)
        {
            SlowerJob slower = new("octo/api", "CI", "test", TimeSpan.FromSeconds(100), TimeSpan.FromSeconds(150));
            string trends = Frame(snapshot with { Totals = snapshot.Totals with { SlowerJobs = [slower, slower], FlakyJobs = [new("octo/web", "CI", "e2e", 1, 9, Now)] } }, view, width, height);
            Assert.Contains("Slower: octo/api test 01:40 → 02:30", trends);
            Assert.Contains("+1 in 'stats'", trends);
            Assert.Contains("Flaky: octo/web e2e on 1 of 9 commits", trends);
        }
        view.MinuteMultipliers = new() { Linux = 1.5m, Windows = 3m, MacOS = 8m };
        output = Frame(snapshot, view, width, height);
        Assert.Contains("Linux 1.5x", output);
        Assert.Contains("Windows 3x", output);
        Assert.Contains("macOS 8x", output);
        Assert.All(output.Split('\n'), line => Assert.True(new Segment(line).CellCount() <= width));
    }

    [Theory]
    [InlineData(60, 20)]
    [InlineData(80, 24)]
    [InlineData(160, 45)]
    public void Header_and_history_show_dollars_without_hiding_runs_that_have_no_price(int width, int height)
    {
        DashboardSnapshot snapshot = Snapshot("history");
        RunHistorySummary totals = new() { TotalRuns = 4, Succeeded = 4, BillableMinutesSaved = 30, LinuxEquivalentMinutesSaved = 60, DollarsSaved = 12.345m };
        var view = new DashboardViewState();
        string header = Header(totals);
        Assert.Contains(width == 60 ? "$12.35" : "60 min, $12.35 saved", header);
        // Dollars alone would look like everything.
        header = Header(totals with { UnpricedRuns = 3 });
        Assert.Contains(width == 60 ? "60 min" : "60 min, $12.35 saved", header);
        header = Header(totals with { DollarsSaved = null, UnpricedRuns = 4 });
        Assert.Contains("60 min", header);
        Assert.DoesNotContain("$", header);
        view.ToggleHistory();
        Assert.Contains("60 min, $12.35", Frame(snapshot with { Totals = totals }, view, width, height));
        string output = Frame(snapshot with { Totals = totals with { DollarsSaved = null, UnpricedRuns = 4 } }, view, width, height);
        Assert.Contains("60 min, --", output);
        Assert.Contains("4 older without a price", output);
        Assert.All(output.Split('\n'), line => Assert.True(new Segment(line).CellCount() <= width));

        string Header(RunHistorySummary value) => Frame(snapshot with { Totals = value }, view, width, height).Split('\n')[0];
    }

    [Theory]
    [InlineData(69.9, "Lime")]
    [InlineData(70, "Yellow")]
    [InlineData(89.9, "Yellow")]
    [InlineData(90, "Red")]
    public void Resource_thresholds_are_consistent_at_the_edges(double percent, string color)
    {
        Assert.Equal(color.ToLowerInvariant(), Display.ResourceColor(percent).ToString());
    }

    [Theory]
    [InlineData(80, 24)]
    [InlineData(100, 30)]
    [InlineData(160, 45)]
    public void Disk_used_percentage_and_low_warning_are_visible_at_terminal_sizes(int width, int height)
    {
        var snapshot = Snapshot("idle") with { Host = new() { SampledAt = Now, CpuPercent = 69.9, MemoryUsedBytes = 70, MemoryTotalBytes = 100,
            Disks = [new("work", 48, 100, true) { WorkBytes = 4_500_000_000 }] } };
        string output = Frame(snapshot, new DashboardViewState(), width, height);
        Assert.All(output.Split('\n', StringSplitOptions.RemoveEmptyEntries), line => Assert.True(new Segment(line.TrimEnd('\r')).CellCount() <= width));
        if (width >= 100)
        {
            Assert.Contains("69.9%", output);
            Assert.Contains("70%", output);
            Assert.Contains(width == 160 ? "52% used" : "52%", output);
            Assert.Contains("48 B free", output);
            Assert.Contains("! LOW", output);
            Assert.Contains("4.2 GiB", output);
        }
        else
        {
            Assert.Contains("Disk 52% used", output);
            Assert.Contains("!", output);
            Assert.Contains("_work: 4.2 GiB", output);
        }
        snapshot = snapshot with { Host = snapshot.Host with { Disks = [new("work", 48, 100, false)] } };
        output = Frame(snapshot, new DashboardViewState(), width, height);
        Assert.Contains("unavailable", output);
        Assert.DoesNotContain("0 B", output);
        snapshot = snapshot with { Host = snapshot.Host with { Disks = [] } };
        output = Frame(snapshot, new DashboardViewState(), width, height);
        Assert.DoesNotContain("0% used", output);
        Assert.Contains("Disk", output);
        Assert.Contains("--", output);
    }

    [Theory]
    [InlineData(80, 24)]
    [InlineData(100, 30)]
    [InlineData(120, 34)]
    [InlineData(160, 45)]
    public void Very_large_disk_keeps_fractional_percentage_and_low_marker_without_clipping(int width, int height)
    {
        long free = long.MaxValue / 2;
        var snapshot = Snapshot("idle") with { Host = new() { SampledAt = Now, Disks = [new("work", free, long.MaxValue, true)] } };
        string output = Frame(snapshot, new(), width, height);
        string[] lines = output.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        string disk = Assert.Single(lines, line => line.Contains("Disk", StringComparison.Ordinal));
        Assert.Contains("50%", disk);
        Assert.Contains("!", disk);
        if (width >= 100) Assert.Contains("! LOW", disk);
        if (width >= 100) Assert.Contains("4 EiB free", disk);
        Assert.True(!disk.Contains('~'), disk);
        Assert.DoesNotContain("…", disk);
        Assert.All(lines, line => Assert.True(new Segment(line.TrimEnd('\r')).CellCount() <= width));

        snapshot = snapshot with { Host = snapshot.Host with { Disks = [new("work", free - long.MaxValue / 1000, long.MaxValue, true)] } };
        disk = Assert.Single(Frame(snapshot, new(), width, height).Split('\n'), line => line.Contains("Disk", StringComparison.Ordinal));
        Assert.Contains("50.1%", disk);
        Assert.Contains("!", disk);
        if (width >= 100) Assert.Contains("! LOW", disk);
        if (width >= 100) Assert.Contains("4 EiB free", disk);
        Assert.True(!disk.Contains('~'), disk);
        Assert.DoesNotContain("…", disk);
    }

    [Fact]
    public void Fleet_gauges_share_ten_cells_when_descriptions_fit_and_four_when_they_do_not()
    {
        const long gib = 1_073_741_824;
        const long tib = 1024 * gib;
        Assert.Equal("1023 GiB", Display.Capacity(tib - gib));
        Assert.Equal("1 TiB", Display.Capacity(tib));
        var snapshot = Snapshot("idle") with { Host = new() { SampledAt = Now, CpuPercent = 50, MemoryUsedBytes = 10 * gib, MemoryTotalBytes = 16 * gib,
            Disks = [new("work", 48, 100, true) { WorkBytes = 4 * gib }] } };
        string output = Frame(snapshot, new(), 120, 34);
        string[] gauges = output.Split('\n').Where(line => line.Contains("CPU", StringComparison.Ordinal) || line.Contains("RAM", StringComparison.Ordinal)
            || line.Contains("Disk", StringComparison.Ordinal)).ToArray();
        Assert.Equal(3, gauges.Length);
        Assert.All(gauges, line => Assert.Equal(10, line.Count(character => character is '█' or '░')));
        Assert.Contains("48 B free ! LOW", output);
        Assert.Contains("_work: 4 GiB", output);
        Assert.DoesNotContain("~", output);

        snapshot = snapshot with { Host = snapshot.Host with { Disks = [new("work", 1024 * gib, 2048 * gib, true) { WorkBytes = 4 * gib }] } };
        output = Frame(snapshot, new(), 100, 30);
        gauges = output.Split('\n').Where(line => line.Contains("CPU", StringComparison.Ordinal) || line.Contains("RAM", StringComparison.Ordinal)
            || line.Contains("Disk", StringComparison.Ordinal)).ToArray();
        Assert.Equal(3, gauges.Length);
        Assert.All(gauges, line =>
        {
            string bar = new(line.Where(character => character is '█' or '░').ToArray());
            Assert.Equal(4, bar.Length);
        });
        Assert.Contains("1 TiB free ! LOW", output);
        Assert.DoesNotContain("~", output);
        Assert.All(output.Split('\n'), line => Assert.True(new Segment(line).CellCount() <= 100));
    }

    [Fact]
    public void Active_step_stays_visible_when_the_window_is_small()
    {
        DashboardSnapshot snapshot = Snapshot("building");
        var view = new DashboardViewState();
        PopulateLogs(view);
        string output = Frame(snapshot, view, 60, 20);
        Assert.Contains("Run tests", output);
        Assert.Contains("+4 more", output);
        Assert.DoesNotContain("Checkout", output);
        Assert.DoesNotContain("Publish artifacts", output);
    }

    [Fact]
    public void Fleet_lists_runner_ids_jobs_and_focus_and_windows_ten_runners()
    {
        DashboardSnapshot snapshot = Snapshot("multi");
        var view = new DashboardViewState();
        string output = Frame(snapshot, view, 160, 45);
        Assert.Contains("first ⚙", output);
        Assert.Contains("octo/api/build [red]safe[/]", output);
        Assert.Contains("second ●", output);
        Assert.Contains("idle", output);
        Assert.DoesNotContain(" > ", output);
        view.CycleRunner(snapshot);
        output = Frame(snapshot, view, 160, 45);
        Assert.Contains(" > first", output);
        RunnerState[] runners = Enumerable.Range(1, 10).Select(index => snapshot.Runners[1] with
            { RunnerId = $"runner-{index:00}", Name = $"display-{index:00}" }).ToArray();
        snapshot = snapshot with { Runners = runners };
        view = new();
        output = Frame(snapshot, view, 160, 45);
        Assert.Contains("+5 more", output);
        Assert.Contains("runner-01", output);
        Assert.DoesNotContain("runner-10", output);
        for (int index = 0; index < 10; index++) view.CycleRunner(snapshot);
        output = Frame(snapshot, view, 160, 45);
        Assert.Contains(" > runner-10", output);
        Assert.Contains("+5 more", output);
        snapshot = snapshot with { Runners = [runners[0]] };
        output = Frame(snapshot, new(), 160, 45);
        Assert.Contains(" > runner-01", output);
    }

    [Fact]
    public void Focus_returns_to_all_runners_when_the_focused_runner_is_removed()
    {
        DashboardSnapshot snapshot = Snapshot("multi");
        var view = new DashboardViewState();
        view.CycleRunner(snapshot);
        string focused = view.FocusedRunnerId!;
        view.SyncRunners(snapshot);
        Assert.Equal(focused, view.FocusedRunnerId);
        view.SyncRunners(snapshot with { Runners = snapshot.Runners.Where(runner => runner.RunnerId != focused).ToArray() });
        Assert.Null(view.FocusedRunnerId);
    }

    [Theory]
    [InlineData(100, 30)]
    [InlineData(120, 30)]
    [InlineData(160, 45)]
    public void Fleet_keeps_focus_id_icon_and_job_when_repository_and_job_are_long(int width, int height)
    {
        DashboardSnapshot snapshot = Snapshot("multi");
        RunnerState runner = snapshot.Runners[0] with { RunnerId = "desktop-payments" };
        runner = runner with { CurrentJob = runner.CurrentJob! with { Repository = "contoso-engineering/payments-service",
            JobName = "build-and-test (windows-latest)" } };
        snapshot = snapshot with { Runners = [runner, snapshot.Runners[1], snapshot.Runners[2]] };
        var view = new DashboardViewState();
        view.CycleRunner(snapshot);
        string[] lines = Frame(snapshot, view, width, height).Split('\n');
        string line = Assert.Single(lines, line => line.Contains("desktop-payments", StringComparison.Ordinal));
        Assert.Contains(" > desktop-payments ⚙ ", line);
        Assert.Contains("build-and-test", line);
        Assert.DoesNotContain("contoso-engineering/payments-service/build-and-test", line);
        Assert.All(lines, line => Assert.True(new Segment(line).CellCount() <= width));
    }

    [Theory]
    [InlineData(80, 24)]
    [InlineData(100, 30)]
    [InlineData(120, 30)]
    [InlineData(160, 45)]
    public void Job_keeps_complete_run_number_after_long_elapsed_and_wide_names(int width, int height)
    {
        DashboardSnapshot snapshot = Snapshot("building");
        RunnerState runner = snapshot.Runners[0];
        JobExecution job = runner.CurrentJob! with { JobName = "長いジョブ名を使う検証と配信のための作業を繰り返して品質を確かめる詳細な確認と実行と公開の確認😀",
            StartedAt = Now.AddHours(-1).AddMinutes(-10), AverageDuration = TimeSpan.FromMinutes(95), RunNumber = 1234, RunId = 5678 };
        snapshot = snapshot with { Runners = [runner with { CurrentJob = job }], RecentRuns = [] };
        string[] lines = Frame(snapshot, new(), width, height).Split('\n');
        string line = Assert.Single(lines, line => line.Contains("Job:", StringComparison.Ordinal));
        Assert.Contains("1:10:00", line);
        Assert.Contains("#1234", line);
        Assert.Contains("長い", line);
        Assert.DoesNotContain("�", line);
        Assert.All(lines, line => Assert.True(new Segment(line).CellCount() <= width));
        var ansi = new TestConsole().Width(width).Height(height).SupportsAnsi(true).SupportsUnicode(true).EmitAnsiSequences();
        ansi.Profile.Capabilities.Links = true;
        ansi.Write(DashboardView.Render(snapshot, new(), width, height, Now));
        Assert.Contains("#1234", ansi.Output);
        Assert.Contains("https://github.com/octo/api/actions/runs/5678", ansi.Output);
        job = job with { JobName = "a-very-long-ascii-job-name-that-must-not-hide-the-run-number" };
        lines = Frame(snapshot with { Runners = [runner with { CurrentJob = job }] }, new(), width, height).Split('\n');
        line = Assert.Single(lines, line => line.Contains("Job:", StringComparison.Ordinal));
        Assert.Contains("#1234", line);
        Assert.Contains("1:10:00", line);
    }

    [Fact]
    public void Job_name_shortening_preserves_whole_terminal_graphemes()
    {
        Assert.Equal("A😀…", BuildPane.Cli.Dashboard.Panes.PaneContent.Shorten("A😀BC", 4));
        Assert.Equal("A…", BuildPane.Cli.Dashboard.Panes.PaneContent.Shorten("A😀BC", 3));
        Assert.Equal("A…", BuildPane.Cli.Dashboard.Panes.PaneContent.Shorten("A😀B", 2));
        Assert.Equal("e\u0301…", BuildPane.Cli.Dashboard.Panes.PaneContent.Shorten("e\u0301BCD", 2));
    }

    [Fact]
    public void Job_drops_average_before_a_large_run_number_in_a_narrow_pane()
    {
        DashboardSnapshot snapshot = Snapshot("building");
        RunnerState runner = snapshot.Runners[0];
        JobExecution job = runner.CurrentJob! with { JobName = "long-job-name-for-narrow-pane", StartedAt = Now.AddHours(-1).AddMinutes(-10),
            AverageDuration = TimeSpan.FromHours(10000), RunNumber = long.MaxValue };
        snapshot = snapshot with { Runners = [runner with { CurrentJob = job }] };
        string line = Assert.Single(Frame(snapshot, new(), 60, 24).Split('\n'), line => line.Contains("Job:", StringComparison.Ordinal));
        Assert.Contains("1:10:00", line);
        Assert.Contains("#9223372036854775807", line);
        Assert.Contains("long-job", line);
        Assert.DoesNotContain("avg", line);
    }

    [Fact]
    public void All_runners_has_no_focus_marker_and_job_prefers_busy_runner()
    {
        DashboardSnapshot snapshot = Snapshot("multi");
        RunnerState busy = snapshot.Runners[0];
        RunnerState idle = snapshot.Runners[1];
        snapshot = snapshot with { Runners = [idle, busy, snapshot.Runners[2]] };
        var view = new DashboardViewState();
        Assert.Equal("first", view.FocusedRunner(snapshot)?.RunnerId);
        string wide = Frame(snapshot, view, 160, 45);
        Assert.DoesNotContain(" > ", wide);
        Assert.Contains("Runner first", wide);
        string narrow = Frame(snapshot, view, 80, 24);
        Assert.Contains("  first", narrow);
        Assert.DoesNotContain("[first]", narrow);
        view.CycleRunner(snapshot);
        Assert.Equal("second", view.FocusedRunner(snapshot)?.RunnerId);
    }

    [Fact]
    public void Paused_position_survives_long_names_filter_and_narrow_footer_never_cuts_off()
    {
        DashboardSnapshot snapshot = Snapshot("multi");
        snapshot = snapshot with { Runners = [snapshot.Runners[0] with { Name = "buildpane-workstation-runner-long" }, snapshot.Runners[1], snapshot.Runners[2]] };
        var view = new DashboardViewState();
        for (int index = 1; index <= 2000; index++) view.Logs.Add(new(index, Now, "first", LogSource.Stdout, LogSeverity.Warning, $"line {index}"));
        view.CycleRunner(snapshot);
        view.TogglePause();
        view.ToggleFilter();
        Frame(snapshot, view, 80, 24);
        view.Logs.Scroll(991);
        string output = Frame(snapshot, view, 80, 24);
        Assert.Contains("[WARN/ERR]", output);
        Assert.Contains("[PAUSED 991/2000]", output);
        Assert.DoesNotContain("~", output.Split('\n').Single(line => line.Contains("Live Output", StringComparison.Ordinal)));
        foreach (int width in Enumerable.Range(120, 7))
        {
            string footer = Frame(snapshot, new() { Mode = DashboardMode.Attached }, width, 30).Split('\n')[^1];
            Assert.Contains("End", footer);
            Assert.DoesNotContain("~", footer);
        }
    }

    [Fact]
    public void Job_progress_counts_known_steps_and_keeps_active_and_hidden_steps()
    {
        DashboardSnapshot snapshot = Snapshot("building");
        string output = Frame(snapshot, new(), 80, 24);
        Assert.Contains("Steps (4/8)", output);
        Assert.Contains("+4 more", output);
        Assert.Contains("Run tests", output);
        RunnerState runner = snapshot.Runners[0];
        JobExecution job = runner.CurrentJob!;
        job = job with { Steps = job.Steps.Select(step => step with { Status = StepStatus.Succeeded }).ToArray() };
        output = Frame(snapshot with { Runners = [runner with { CurrentJob = job }] }, new(), 160, 45);
        Assert.Contains("Steps (8/8)", output);
        output = Frame(snapshot with { Runners = [runner with { CurrentJob = job with { Steps = [] } }] }, new(), 160, 45);
        Assert.Contains("Steps (0/0)", output);
        Assert.Contains("Waiting for step telemetry", output);
    }

    [Fact]
    public void Job_average_is_the_one_of_the_snapshot_and_only_warns_above_one_and_a_half()
    {
        DashboardSnapshot snapshot = Snapshot("building");
        RunnerState runner = snapshot.Runners[0];
        JobExecution job = runner.CurrentJob! with { JobKey = "build", StartedAt = Now.AddMinutes(-2), RunNumber = 45, RunId = 123 };
        JobExecution prior = job with { Id = Guid.NewGuid(), StartedAt = Now.AddHours(-1), CompletedAt = Now.AddHours(-1).AddMinutes(2), Result = JobResult.Succeeded };
        snapshot = snapshot with { Runners = [runner with { CurrentJob = job }], RecentRuns = [] };
        Assert.DoesNotContain("avg", Frame(snapshot, new(), 160, 45));
        // Eight recent runs are not enough to tell matrix jobs apart.
        snapshot = snapshot with { RecentRuns = [prior] };
        Assert.DoesNotContain("avg", Frame(snapshot, new(), 160, 45));
        snapshot = snapshot with { Runners = [runner with { CurrentJob = job with { AverageDuration = TimeSpan.FromSeconds(80) } }], RecentRuns = [] };
        Assert.Contains("02:00 / ~01:20 avg", Frame(snapshot, new(), 160, 45));
        Assert.NotEqual(Color.Yellow, ElapsedColor(snapshot));
        snapshot = snapshot with { Runners = [runner with { CurrentJob = job with { AverageDuration = TimeSpan.FromSeconds(79) } }] };
        Assert.Equal(Color.Yellow, ElapsedColor(snapshot));
    }

    [Fact]
    public void Job_run_links_are_escaped_validated_and_plain_without_link_support()
    {
        DashboardSnapshot snapshot = Snapshot("building");
        RunnerState runner = snapshot.Runners[0];
        JobExecution job = runner.CurrentJob! with { RunNumber = 45, RunId = 123 };
        snapshot = snapshot with { Runners = [runner with { CurrentJob = job }] };
        var ansi = new TestConsole().Width(160).Height(45).SupportsAnsi(true).SupportsUnicode(true).EmitAnsiSequences();
        ansi.Profile.Capabilities.Links = true;
        ansi.Write(DashboardView.Render(snapshot, new(), 160, 45, Now));
        Assert.Contains("#45", ansi.Output);
        Assert.Contains("\e]8;", ansi.Output);
        Assert.Contains("https://github.com/octo/api/actions/runs/123", ansi.Output);
        var plain = new TestConsole().Width(160).Height(45).SupportsAnsi(true).SupportsUnicode(true).EmitAnsiSequences();
        plain.Profile.Capabilities.Links = false;
        plain.Write(DashboardView.Render(snapshot, new(), 160, 45, Now));
        Assert.Contains("#45", plain.Output);
        Assert.DoesNotContain("\e]8;", plain.Output);
        foreach (string repository in new[] { "evil/../repo", "evil/repo?x=1", "https://evil.test/repo", "owner/repo\nbad" })
        {
            ansi = new TestConsole().Width(160).Height(45).SupportsAnsi(true).SupportsUnicode(true).EmitAnsiSequences();
            ansi.Profile.Capabilities.Links = true;
            ansi.Write(DashboardView.Render(snapshot with { Runners = [runner with { CurrentJob = job with { Repository = repository } }] }, new(), 160, 45, Now));
            Assert.DoesNotContain("\e]8;", ansi.Output);
            Assert.Contains("#45", ansi.Output);
        }
    }

    [Fact]
    public void Idle_card_shows_default_and_custom_runs_on_labels_once()
    {
        DashboardSnapshot snapshot = Snapshot("idle");
        RunnerState runner = snapshot.Runners[0] with { Labels = ["gpu", "self-hosted"] };
        snapshot = snapshot with { Runners = [runner] };
        string output = Frame(snapshot, new(), 80, 24);
        Assert.Contains("self-hosted", output);
        Assert.Contains(OperatingSystem.IsWindows() ? "Windows" : OperatingSystem.IsMacOS() ? "macOS" : "Linux", output);
        Assert.Contains(System.Runtime.InteropServices.RuntimeInformation.OSArchitecture == System.Runtime.InteropServices.Architecture.Arm64 ? "ARM64" : "X64", output);
        Assert.Contains("gpu", output);
        Assert.Equal(1, output.Split("self-hosted", StringSplitOptions.None).Length - 1);
    }

    [Fact]
    public void Unknown_step_results_are_dim_unknowns_not_passes()
    {
        DashboardSnapshot snapshot = Snapshot("building");
        RunnerState runner = snapshot.Runners[0];
        JobExecution job = runner.CurrentJob!;
        JobStep[] steps = job.Steps.ToArray();
        steps[2] = steps[2] with { Status = StepStatus.Unknown, CompletedAt = null };
        snapshot = snapshot with { Runners = [runner with { CurrentJob = job with { Steps = steps } }] };
        string output = Frame(snapshot, new DashboardViewState(), 160, 45);
        Assert.Contains("? Build solution", output);
        Assert.DoesNotContain("✓ Build solution", output);
        Assert.DoesNotContain("✖ Build solution", output);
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
        var keys = new FakeKeys('n', 'n', 'p', 'f', 'h', '?', 'r');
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
        view.CycleRunner(snapshot);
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
    public void D_targets_one_runner_or_explicit_focus_and_renders_at_both_widths()
    {
        DashboardSnapshot snapshot = Snapshot("multi");
        var view = new DashboardViewState();
        var controller = new HotkeyController(new FakeKeys('d'));
        Assert.Empty(controller.Poll(snapshot, view));
        Assert.Contains("Select a runner", view.Notice);
        view.CycleRunner(snapshot);
        view.CycleRunner(snapshot);
        DashboardSnapshot replaced = snapshot with { Runners = [snapshot.Runners[0], snapshot.Runners[1] with { RunnerId = "third" }] };
        Assert.Empty(new HotkeyController(new FakeKeys('d')).Poll(replaced, view));
        Assert.Null(view.FocusedRunnerId);
        view.CycleRunner(snapshot);
        view.CycleRunner(snapshot);
        DashboardCommand pause = Assert.Single(new HotkeyController(new FakeKeys('d')).Poll(snapshot, view));
        Assert.Equal(DashboardCommandKind.PauseRunner, pause.Kind);
        Assert.Equal("second", pause.RunnerId);
        snapshot = snapshot with { Runners = [snapshot.Runners[1] with { Status = RunnerStatus.Paused }] };
        DashboardCommand resume = Assert.Single(new HotkeyController(new FakeKeys('d')).Poll(snapshot, view));
        Assert.Equal(DashboardCommandKind.ResumeRunner, resume.Kind);
        foreach (int width in new[] { 80, 160 })
        {
            string frame = Frame(snapshot, new(), width, width == 80 ? 24 : 45);
            Assert.Contains("[D]", frame);
            Assert.Contains("Paused", frame);
            Assert.All(frame.Split('\n'), line => Assert.True(line.Length <= width));
        }
        snapshot = Snapshot("multi");
        snapshot = snapshot with { Runners = [snapshot.Runners[0] with { Status = RunnerStatus.Draining }, snapshot.Runners[1] with { Status = RunnerStatus.Paused }] };
        foreach (int width in new[] { 80, 160 })
        {
            string[] lines = Frame(snapshot, new(), width, width == 80 ? 24 : 45).Split('\n');
            Assert.Contains("1 draining", lines[1]);
            Assert.Contains("1 paused", lines[1]);
        }
    }

    [Fact]
    public void A_asks_what_to_do_with_all_runners()
    {
        DashboardSnapshot snapshot = Snapshot("multi");
        RunnerState busy = snapshot.Runners[0];
        snapshot = snapshot with { Runners = [busy, busy with { RunnerId = "held", Status = RunnerStatus.Paused, CurrentJob = null, Hold = new("on battery") }, busy with { RunnerId = "paused", Status = RunnerStatus.Paused, CurrentJob = null }] };
        var view = new DashboardViewState { Mode = DashboardMode.Attached };
        HotkeyController Press(params char[] keys) { var hotkeys = new HotkeyController(new FakeKeys(keys)); Assert.Empty(hotkeys.Poll(snapshot, view)); return hotkeys; }

        Assert.Empty(Press('a').AllRequests);
        Assert.Contains("All runners? [P] Pause 2, 1 job will finish first [R] Resume 1 [N] No", Frame(snapshot, view, 80, 24));
        Assert.Empty(Press('n').AllRequests);
        Assert.Null(view.AllRequest);
        (bool pause, IReadOnlyList<string> runners) = Assert.Single(Press('a', 'p').AllRequests);
        Assert.True(pause);
        Assert.Equal(["first", "held"], runners);
        (pause, runners) = Assert.Single(Press('a', 'r').AllRequests);
        Assert.False(pause);
        Assert.Equal(["paused"], runners);
        // Another key withdraws the question and then does its own work.
        Assert.Empty(Press('a', '?').AllRequests);
        Assert.True(view.HelpOpen);
        Assert.Null(view.AllRequest);
        snapshot = snapshot with { Runners = [busy] };
        Press('a');
        Assert.DoesNotContain("Resume", view.VisibleNotice);
        snapshot = snapshot with { Runners = [] };
        Press('n', 'a');
        Assert.Null(view.AllRequest);
    }

    [Fact]
    public void C_asks_first_and_cancels_only_the_job_it_asked_about()
    {
        DashboardSnapshot snapshot = Snapshot("multi");
        JobExecution job = snapshot.Runners[0].CurrentJob!;
        var view = new DashboardViewState();
        DashboardCommand? Press(char key) => new HotkeyController(new FakeKeys(key)).Poll(snapshot, view).SingleOrDefault();

        Assert.Null(Press('c'));
        Assert.Contains("Select a runner", view.VisibleNotice);
        view.CycleRunner(snapshot);
        Assert.Null(Press('c'));
        Assert.Contains("Cancel this job? [Y] Yes  [N] No: build [red]safe[/] on first", view.VisibleNotice);
        Assert.Null(Press('n'));
        Assert.Null(view.CancelRequest);
        Assert.Equal("first", view.FocusedRunnerId);
        Assert.Null(Press('y'));

        Press('c');
        Assert.Null(Press('p'));
        Assert.True(view.Paused);
        Assert.Null(Press('y'));

        Press('c');
        DashboardCommand cancel = Press('y')!;
        Assert.Equal(new DashboardCommand(DashboardCommandKind.CancelJob, "first", JobId: job.Id), cancel);
        Assert.Null(Press('y'));

        Press('c');
        snapshot = snapshot with { Runners = [snapshot.Runners[0] with { CurrentJob = job with { Id = Guid.NewGuid() } }, .. snapshot.Runners.Skip(1)] };
        Assert.Null(Press('y'));
        Assert.Contains("already finished", view.VisibleNotice);

        Press('c');
        snapshot = snapshot with { Runners = [snapshot.Runners[0] with { CurrentJob = null }, .. snapshot.Runners.Skip(1)] };
        Assert.Null(Press('n'));
        Assert.Equal("first", view.FocusedRunnerId);

        view.CycleRunner(snapshot);
        Assert.Null(Press('c'));
        Assert.Contains("no active job", view.VisibleNotice);
        Assert.Null(view.CancelRequest);

        view.ToggleHistory();
        Assert.Null(Press('c'));
        Assert.Contains("Close history", view.VisibleNotice);
    }

    [Theory]
    [InlineData(80, 24)]
    [InlineData(160, 45)]
    public void Cancel_key_question_and_help_are_visible_and_fit(int width, int height)
    {
        DashboardSnapshot snapshot = Snapshot("long");
        var view = new DashboardViewState { Mode = DashboardMode.Attached };
        view.AskCancel(snapshot.Runners[0], snapshot.Runners[0].CurrentJob!);
        string frame = Frame(snapshot, view, width, height);
        Assert.Contains("Cancel this job? [Y] Yes  [N] No: xxx", frame);
        Assert.Contains("Cancel", frame.Split('\n')[^1]);
        Assert.All(frame.Split('\n'), line => Assert.True(new Segment(line).CellCount() <= width));
        view.ClearCancel();
        view.ToggleHelp();
        frame = Frame(snapshot, view, width, height);
        Assert.Contains("C  Cancel the focused runner's job", frame);
        Assert.DoesNotContain("~", string.Join('\n', frame.Split('\n').Skip(2).Take(10)));
        foreach (var (w, h) in new[] { (1, 1), (5, 3), (20, 4), (40, 8), (75, 12), (86, 12) })
        {
            var tiny = new DashboardViewState();
            tiny.AskCancel(snapshot.Runners[0], snapshot.Runners[0].CurrentJob!);
            string[] lines = Frame(snapshot, tiny, w, h).Split('\n');
            Assert.Equal(h, lines.Length);
            Assert.All(lines, line => Assert.True(new Segment(line).CellCount() <= w));
        }
    }

    [Theory]
    [InlineData(60, 20)]
    [InlineData(80, 24)]
    [InlineData(160, 45)]
    public void History_selects_failed_runs_renders_details_and_keeps_log_keys_when_closed(int width, int height)
    {
        DashboardSnapshot snapshot = Snapshot("history");
        JobExecution failed = snapshot.RecentRuns[1] with { FailingStep = "tests", LogExcerpt = "error line one\nerror line two" };
        snapshot = snapshot with { RecentRuns = [snapshot.RecentRuns[0], failed] };
        var view = new DashboardViewState();
        var controller = new HotkeyController(new FakeKeys());
        controller.Handle(new('h', ConsoleKey.H, false, false, false), snapshot, view);
        controller.Handle(Key(ConsoleKey.DownArrow), snapshot, view);
        Assert.Equal(1, view.HistoryIndex);
        controller.Handle(Key(ConsoleKey.Enter), snapshot, view);
        Assert.Equal(failed.Id, view.HistorySelection);
        view.SetHistoryDetail(failed.Id, failed);
        string frame = Frame(snapshot, view, width, height);
        Assert.Contains("Failing step: tests", frame);
        Assert.Contains("error line one", frame);
        Assert.All(frame.Split('\n'), line => Assert.True(new Segment(line).CellCount() <= width));
        controller.Handle(new('x', ConsoleKey.X, false, false, false), snapshot, view);
        Assert.True(view.HistoryConfirm);
        Assert.Contains("Rerun failed jobs?", Frame(snapshot, view, width, height));
        controller.Handle(Key(ConsoleKey.Escape), snapshot, view);
        Assert.False(view.HistoryConfirm);
        // Another question takes the place of this one, so its answer reruns nothing.
        controller.Handle(new('x', ConsoleKey.X, false, false, false), snapshot, view);
        controller.Handle(new('a', ConsoleKey.A, false, false, false), snapshot, view);
        controller.Handle(new('y', ConsoleKey.Y, false, false, false), snapshot, view);
        Assert.Empty(controller.RerunRequests);
        controller.Handle(Key(ConsoleKey.Escape), snapshot, view);
        Assert.Null(view.HistorySelection);
        controller.Handle(Key(ConsoleKey.Escape), snapshot, view);
        Assert.False(view.HistoryOpen);
        view.Logs.Add(new(1, Now, null, LogSource.Stdout, LogSeverity.Info, "one"));
        view.Logs.Add(new(2, Now, null, LogSource.Stdout, LogSeverity.Info, "two"));
        view.TogglePause();
        view.Logs.SetPageSize(1);
        controller.Handle(Key(ConsoleKey.UpArrow), snapshot, view);
        Assert.Equal(1, view.Logs.Offset);
    }

    [Fact]
    public async Task Attached_history_loads_excerpts_on_demand_and_rerun_is_confirmed_without_blocking_rendering()
    {
        DashboardSnapshot snapshot = Snapshot("history");
        JobExecution selected = snapshot.RecentRuns[1] with { RunId = 42, FailingStep = "tests", LogExcerpt = "safe ***" };
        snapshot = snapshot with { RecentRuns = [selected with { LogExcerpt = null }] };
        var source = new FakeSource(DashboardMode.Attached) { Snapshot = snapshot };
        var history = new History { Jobs = [selected], Hold = true };
        var processes = new RerunProcesses();
        var rerun = new RerunService(history, new Config(new()), new RerunGitHub(), processes, new SecretRedactor());
        var console = new LiveConsole(80, 24);
        var keys = new FakeKeys();
        var time = new FakeTimeProvider(Now);
        Task<string?> running = new DashboardApp(console, source, keys, time, history: history, rerun: rerun).RunAsync(TestContext.Current.CancellationToken);
        Assert.Null(history.Last);
        keys.Add('h');
        keys.Add(ConsoleKey.Enter);
        await WaitForAsync(() => { time.Advance(TimeSpan.FromMilliseconds(200)); return history.Last?.Id == selected.Id; });
        Assert.True(history.Last!.IncludeExcerpt);
        Assert.False(running.IsCompleted);
        history.Release.TrySetResult();
        await WaitForAsync(() => { time.Advance(TimeSpan.FromMilliseconds(200)); return console.Output.Contains("safe ***", StringComparison.Ordinal); });
        Assert.Contains("Failing step: tests", console.Output);
        keys.Add('x');
        await WaitForAsync(() => { time.Advance(TimeSpan.FromMilliseconds(200)); return console.Output.Contains("Rerun failed jobs?", StringComparison.Ordinal); });
        Assert.Equal(0, processes.Calls);
        keys.Add('y');
        await WaitForAsync(() => { time.Advance(TimeSpan.FromMilliseconds(200)); return processes.Calls == 1; });
        Assert.Equal(["run", "rerun", "42", "--failed", "--repo", "octo/api"], processes.Spec!.Arguments);
        Assert.False(running.IsCompleted);
        processes.Release.TrySetResult();
        await WaitForAsync(() => { time.Advance(TimeSpan.FromMilliseconds(200)); return console.Output.Contains("Requested rerun of failed jobs.", StringComparison.Ordinal); });
        keys.Add('q');
        time.Advance(TimeSpan.FromMilliseconds(200));
        await running.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
    }

    [Fact]
    public void History_selection_and_highlight_follow_identity_when_new_runs_are_prepended()
    {
        DashboardSnapshot snapshot = Snapshot("history");
        JobExecution selected = snapshot.RecentRuns[0] with { JobName = "run-42", RunId = 42 };
        JobExecution next = snapshot.RecentRuns[1] with { JobName = "run-43", RunId = 43 };
        snapshot = snapshot with { RecentRuns = [selected, next] };
        var view = new DashboardViewState();
        view.ToggleHistory();
        view.SyncHistory(snapshot);
        Assert.Same(selected, view.SelectHistory(snapshot));
        view.EscapeHistory();
        JobExecution newest = selected with { Id = Guid.NewGuid(), JobName = "run-99", RunId = 99 };
        snapshot = snapshot with { RecentRuns = [newest, selected, next] };
        view.SyncHistory(snapshot);
        Assert.Equal(1, view.HistoryIndex);
        string frame = Frame(snapshot, view, 80, 24);
        Assert.Contains(">✓ octo/api  run-42", frame);
        Assert.DoesNotContain(">✓ octo/api  run-99", frame);
        Assert.Same(selected, view.SelectHistory(snapshot));
        Assert.Equal(selected.Id, view.HistorySelection);
        Assert.Same(selected, view.SelectedHistoryJob(snapshot));
        Assert.Equal(42, view.SelectedHistoryJob(snapshot)?.RunId);
        snapshot = snapshot with { RecentRuns = [newest, next] };
        Assert.Same(selected, view.SelectedHistoryJob(snapshot));
        view.EscapeHistory();
        Assert.Same(selected, view.SelectedHistoryJob(snapshot, selected.Id));
    }

    [Fact]
    public async Task Refreshed_selection_reruns_its_identity_and_overlapping_requests_report_only_on_their_own_runs()
    {
        DashboardSnapshot snapshot = Snapshot("history");
        JobExecution first = snapshot.RecentRuns[1] with { JobName = "first-run", RunId = 42 };
        JobExecution second = snapshot.RecentRuns[0] with { JobName = "second-run", RunId = 43 };
        snapshot = snapshot with { RecentRuns = [first, second] };
        var source = new FakeSource(DashboardMode.Attached) { Snapshot = snapshot };
        var history = new History { Jobs = [first, second] };
        var processes = new RerunProcesses { Failure = "first failure" };
        var rerun = new RerunService(history, new Config(new()), new RerunGitHub(), processes, new SecretRedactor());
        var console = new LiveConsole(80, 24);
        var keys = new FakeKeys();
        var time = new FakeTimeProvider(Now);
        Task<string?> running = new DashboardApp(console, source, keys, time, history: history, rerun: rerun).RunAsync(TestContext.Current.CancellationToken);
        keys.Add('h');
        keys.Add(ConsoleKey.Enter);
        await WaitForAsync(() => { time.Advance(TimeSpan.FromMilliseconds(200)); return console.Output.Contains("Failing step: unknown", StringComparison.Ordinal); });
        keys.Add('x');
        await WaitForAsync(() => { time.Advance(TimeSpan.FromMilliseconds(200)); return console.Output.Contains("Rerun failed jobs?", StringComparison.Ordinal); });
        JobExecution newest = first with { Id = Guid.NewGuid(), JobName = "newest-run", RunId = 99 };
        source.Snapshot = snapshot with { RecentRuns = [newest, first, second] };
        keys.Add('y');
        await WaitForAsync(() => { time.Advance(TimeSpan.FromMilliseconds(200)); return processes.Calls == 1; });
        Assert.Equal(["run", "rerun", "42", "--failed", "--repo", "octo/api"], processes.Spec!.Arguments);
        keys.Add(ConsoleKey.Escape);
        keys.Add(ConsoleKey.DownArrow);
        keys.Add(ConsoleKey.Enter);
        await WaitForAsync(() => { time.Advance(TimeSpan.FromMilliseconds(200)); return console.Output.Contains("second-run", StringComparison.Ordinal); });
        keys.Add('x');
        keys.Add('y');
        await WaitForAsync(() => { time.Advance(TimeSpan.FromMilliseconds(200)); return console.Output.Contains("Another rerun is already in progress", StringComparison.Ordinal); });
        Assert.Equal(1, processes.Calls);
        int start = console.Output.Length;
        processes.Release.TrySetResult();
        await processes.Completed.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        await WaitForAsync(() => { time.Advance(TimeSpan.FromMilliseconds(200)); return console.Output.Length > start; });
        Assert.DoesNotContain("first failure", console.Output[start..]);
        keys.Add(ConsoleKey.Escape);
        keys.Add(ConsoleKey.UpArrow);
        keys.Add(ConsoleKey.Enter);
        await WaitForAsync(() => { time.Advance(TimeSpan.FromMilliseconds(200)); return console.Output.Contains("first failure", StringComparison.Ordinal); });
        Assert.Equal(1, processes.Calls);
        keys.Add('q');
        time.Advance(TimeSpan.FromMilliseconds(200));
        await running.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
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

    [Theory]
    [InlineData(80, 24)]
    [InlineData(160, 45)]
    [InlineData(60, 20)]
    [InlineData(20, 8)]
    [InlineData(1, 1)]
    public void Log_gutter_and_runner_scope_fit_terminal(int width, int height)
    {
        DashboardSnapshot snapshot = Snapshot("multi");
        var view = new DashboardViewState();
        view.Logs.Add(new(1, Now, "first", LogSource.Stdout, LogSeverity.Info, "plain message"));
        view.Logs.Add(new(2, Now, "first", LogSource.Step, LogSeverity.Info, "step message"));
        view.Logs.Add(new(3, Now, "first", LogSource.Stderr, LogSeverity.Warning, "warning message"));
        view.Logs.Add(new(4, Now, "first", LogSource.Stderr, LogSeverity.Error, "error message"));
        view.Logs.Add(new(5, Now, "second", LogSource.Stdout, LogSeverity.Info, "other runner"));
        view.Logs.Add(new(6, Now, null, LogSource.BuildPane, LogSeverity.Info, "global message"));
        string all = Frame(snapshot, view, width, height);
        Assert.All(all.Split('\n'), line => Assert.True(new Segment(line).CellCount() <= width));
        if (width >= 80)
        {
            Assert.Contains("[ALL RUNNERS]", all);
            int[] columns = all.Split('\n').Where(line => line.Contains("plain message", StringComparison.Ordinal) ||
                    line.Contains("step message", StringComparison.Ordinal) || line.Contains("warning message", StringComparison.Ordinal) ||
                    line.Contains("error message", StringComparison.Ordinal))
                .Select(line => line.Contains("plain message", StringComparison.Ordinal) ? line.IndexOf("plain message", StringComparison.Ordinal)
                    : line.Contains("step message", StringComparison.Ordinal) ? line.IndexOf("step message", StringComparison.Ordinal)
                    : line.Contains("warning message", StringComparison.Ordinal) ? line.IndexOf("warning message", StringComparison.Ordinal)
                    : line.IndexOf("error message", StringComparison.Ordinal)).ToArray();
            Assert.Equal(4, columns.Length);
            Assert.Single(columns.Distinct());
            Assert.Contains("other runner", all);
            Assert.Contains("global message", all);
        }
        view.CycleRunner(snapshot);
        string first = Frame(snapshot, view, width, height);
        if (width >= 80)
        {
            Assert.Contains("[first]", first);
            Assert.DoesNotContain("other runner", first);
            Assert.DoesNotContain("global message", first);
        }
        view.CycleRunner(snapshot);
        string second = Frame(snapshot, view, width, height);
        if (width >= 80)
        {
            Assert.Contains("[second]", second);
            Assert.Contains("other runner", second);
            Assert.DoesNotContain("step message", second);
        }
        view.CycleRunner(snapshot);
        Assert.Equal("third", view.FocusedRunnerId);
        view.CycleRunner(snapshot);
        Assert.Null(view.FocusedRunnerId);
        Assert.Contains("[ALL RUNNERS]", Frame(snapshot, view, 160, 45));
        Assert.Contains("[first]", Frame(Snapshot("idle"), new(), 160, 45));
    }

    [Fact]
    public void Scrollback_bounds_filters_runner_changes_resize_and_live_tail()
    {
        var view = new DashboardViewState(30);
        var snapshot = Snapshot("multi");
        for (int index = 1; index <= 24; index++)
            view.Logs.Add(new(index, Now, index % 2 == 0 ? "second" : "first", LogSource.Stdout,
                index % 3 == 0 ? LogSeverity.Warning : LogSeverity.Info,
                index % 3 == 0 ? $"warning: retrying operation {index}" : $"Running dashboard fixture step {index}"));
        Frame(snapshot, view, 80, 24);
        view.TogglePause();
        var input = new FakeKeys();
        var keys = new HotkeyController(input);
        input.Add(ConsoleKey.UpArrow);
        Assert.Empty(keys.Poll(snapshot, view));
        Assert.Equal(1, view.Logs.Offset);
        keys.Handle(Key(ConsoleKey.PageUp), snapshot, view);
        Assert.Equal(9, view.Logs.Offset);
        keys.Handle(Key(ConsoleKey.PageUp), snapshot, view);
        Assert.Equal(16, view.Logs.Offset);
        keys.Handle(Key(ConsoleKey.DownArrow), snapshot, view);
        Assert.Equal(15, view.Logs.Offset);
        view.Logs.Add(new(25, Now, "first", LogSource.Stdout, LogSeverity.Info, "new while paused"));
        Assert.DoesNotContain(view.Logs.Visible(), entry => entry.Text == "new while paused");
        string narrow = Frame(snapshot, view, 80, 24);
        Assert.Contains("[PAUSED 15/24]", narrow);
        WriteFrame(80, 24, "scrollback", narrow);
        view.ToggleFilter();
        Assert.Equal(0, view.Logs.Offset);
        Assert.Contains("[PAUSED 0/8]", Frame(snapshot, view, 80, 24));
        view.ToggleFilter();
        keys.Handle(Key(ConsoleKey.PageUp), snapshot, view);
        Assert.Equal(8, view.Logs.Offset);
        view.CycleRunner(snapshot);
        Frame(snapshot, view, 80, 24);
        Assert.Equal(4, view.Logs.Offset);
        Assert.Contains("[PAUSED 4/12]", Frame(snapshot, view, 80, 24));
        Frame(snapshot, view, 160, 45);
        Assert.Equal(0, view.Logs.Offset);
        view.CycleRunner(snapshot);
        view.CycleRunner(snapshot);
        view.CycleRunner(snapshot);
        view.Logs.Scroll(8);
        string wide = Frame(snapshot, view, 160, 45);
        Assert.Contains("[PAUSED 8/24]", wide);
        WriteFrame(160, 45, "scrollback", wide);
        keys.Handle(Key(ConsoleKey.End), snapshot, view);
        Assert.False(view.Paused);
        Assert.Contains(view.Logs.Visible(), entry => entry.Text == "new while paused");
        keys.Handle(Key(ConsoleKey.UpArrow), snapshot, view);
        Assert.Equal(0, view.Logs.Offset);
        var empty = new LogBuffer();
        empty.SetPaused(true);
        empty.ScrollPage(1);
        Assert.Empty(empty.Window(4));
        var shortBuffer = new LogBuffer(3);
        shortBuffer.Add(new(1, Now, null, LogSource.Stdout, LogSeverity.Info, "only"));
        shortBuffer.SetPaused(true);
        shortBuffer.Scroll(int.MaxValue);
        Assert.Equal(0, shortBuffer.Offset);
        Assert.Equal("only", Assert.Single(shortBuffer.Window(4)).Text);
    }

    [Fact]
    public void Runner_cycle_includes_all_and_restart_never_guesses_among_multiple_runners()
    {
        DashboardSnapshot snapshot = Snapshot("multi");
        var view = new DashboardViewState();
        var keys = new HotkeyController(new FakeKeys());
        Assert.Empty(keys.Poll(snapshot, view));
        Assert.Null(keys.Handle(Key(ConsoleKey.R), snapshot, view));
        Assert.Contains("Select a runner", view.Notice);
        view.CycleRunner(snapshot);
        Assert.Equal("first", view.FocusedRunnerId);
        view.CycleRunner(snapshot);
        Assert.Equal("second", view.FocusedRunnerId);
        view.CycleRunner(snapshot);
        Assert.Equal("third", view.FocusedRunnerId);
        view.CycleRunner(snapshot);
        Assert.Null(view.FocusedRunnerId);
        Assert.Null(view.LogRunner(snapshot));
        Assert.Equal("first", view.LogRunner(Snapshot("idle"))?.RunnerId);
        view.CycleRunner(Snapshot("idle"));
        Assert.Null(view.FocusedRunnerId);
        view.CycleRunner(snapshot);
        DashboardSnapshot remaining = snapshot with { Runners = [snapshot.Runners[1]] };
        Assert.Equal("second", view.LogRunner(remaining)?.RunnerId);
        view.CycleRunner(remaining);
        Assert.Null(view.FocusedRunnerId);
    }

    [Fact]
    public async Task Watch_dashboard_uses_configured_log_capacity()
    {
        var source = new FakeSource(DashboardMode.Attached);
        var console = new LiveConsole(80, 24).Interactive();
        var time = new FakeTimeProvider(Now);
        var keys = new FakeKeys();
        int sequence = 0;
        foreach (string value in new[] { "oldest", "second", "third", "fourth" })
            source.Add(new LogEntry(++sequence, Now, null, LogSource.Stdout, LogSeverity.Info, value));
        Task display = WatchCommand.DisplayAsync(new CommandOutput(console), source, new(), keys, time, TestContext.Current.CancellationToken,
            new Config(new() { Settings = new() { LogBufferLines = 3 } }));
        await WaitForAsync(() => { time.Advance(TimeSpan.FromMilliseconds(200)); return console.Output.Contains("fourth", StringComparison.Ordinal); });
        Assert.DoesNotContain("oldest", console.Output);
        Assert.Contains("second", console.Output);
        Assert.Contains("third", console.Output);
        source.Complete(null, false);
        await display.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task Watch_notify_emits_osc9_once_and_plain_modes_never_emit_it()
    {
        var source = new FakeSource(DashboardMode.Attached);
        JobExecution job = Snapshot("building").Runners[0].CurrentJob!;
        source.Snapshot = Snapshot("building");
        var console = new LiveConsole(80, 24).Interactive();
        var time = new FakeTimeProvider(Now);
        Task display = WatchCommand.DisplayAsync(new CommandOutput(console, outputRedirected: false), source, new() { Notify = true }, new FakeKeys(), time, TestContext.Current.CancellationToken);
        await WaitForAsync(() => { time.Advance(TimeSpan.FromMilliseconds(200)); return console.Output.Contains("BuildPane", StringComparison.Ordinal); });
        source.Snapshot = source.Snapshot with { Runners = [source.Snapshot.Runners[0] with { CurrentJob = null, LastJob = job with { JobName = "notify-test", CompletedAt = Now.AddSeconds(1), Result = JobResult.Failed } }] };
        await WaitForAsync(() => { time.Advance(TimeSpan.FromMilliseconds(200)); return console.Output.Contains("\e]9;BuildPane: notify-test failed\a", StringComparison.Ordinal); });
        time.Advance(TimeSpan.FromMilliseconds(200));
        source.Complete(null, false);
        await display.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Equal(1, console.Output.Split("\e]9;", StringSplitOptions.None).Length - 1);

        foreach (WatchSettings settings in new[] { new WatchSettings { NoTui = true, Notify = true }, new WatchSettings { Json = true, Notify = true } })
        {
            var plain = new FakeSource(DashboardMode.Attached);
            var output = new LiveConsole(80, 24);
            plain.Complete(null, false);
            await WatchCommand.DisplayAsync(new CommandOutput(output), plain, settings, new FakeKeys(), time, TestContext.Current.CancellationToken);
            Assert.DoesNotContain("\e]9;", output.Output);
        }
        var redirected = new FakeSource(DashboardMode.Attached);
        var redirectedConsole = new LiveConsole(80, 24).Interactive();
        var redirectedTime = new FakeTimeProvider(Now);
        redirected.Snapshot = Snapshot("building");
        Task redirectedDisplay = WatchCommand.DisplayAsync(new CommandOutput(redirectedConsole, outputRedirected: true), redirected,
            new() { Notify = true }, new FakeKeys(), redirectedTime, TestContext.Current.CancellationToken);
        await WaitForAsync(() => { redirectedTime.Advance(TimeSpan.FromMilliseconds(200)); return redirectedConsole.Output.Contains("BuildPane", StringComparison.Ordinal); });
        redirected.Snapshot = redirected.Snapshot with { Runners = [redirected.Snapshot.Runners[0] with { CurrentJob = null, LastJob = job with { JobName = "redirected-test", CompletedAt = Now.AddSeconds(1), Result = JobResult.Failed } }] };
        await WaitForAsync(() => { redirectedTime.Advance(TimeSpan.FromMilliseconds(200)); return redirectedConsole.Output.Contains("redirected-test", StringComparison.Ordinal); });
        redirected.Complete(null, false);
        await redirectedDisplay.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.DoesNotContain("\e]9;", redirectedConsole.Output);
    }

    [Fact]
    public async Task Watch_notify_announces_the_final_job_when_it_finishes_with_source_completion()
    {
        var source = new FakeSource(DashboardMode.Attached) { Snapshot = Snapshot("building") };
        JobExecution job = source.Snapshot.Runners[0].CurrentJob!;
        var console = new LiveConsole(80, 24).Interactive();
        var time = new FakeTimeProvider(Now);
        Task display = WatchCommand.DisplayAsync(new CommandOutput(console, outputRedirected: false), source, new() { Notify = true },
            new FakeKeys(), time, TestContext.Current.CancellationToken);
        await WaitForAsync(() => console.Output.Contains("BuildPane", StringComparison.Ordinal));
        source.Snapshot = source.Snapshot with { Runners = [source.Snapshot.Runners[0] with { Status = RunnerStatus.Stopped, CurrentJob = null,
            LastJob = job with { JobName = "final-job", CompletedAt = Now, Result = JobResult.Failed } }] };
        source.Complete(null, false);

        await display.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        Assert.Contains("\e]9;BuildPane: final-job failed\a", console.Output);
        Assert.Equal(1, console.Output.Split("\e]9;", StringSplitOptions.None).Length - 1);
    }

    [Fact]
    public async Task Watch_attaches_with_invalid_config_but_local_watch_reports_it()
    {
        var source = new FakeSource(DashboardMode.Attached);
        var console = new LiveConsole(80, 24).Interactive();
        var time = new FakeTimeProvider(Now);
        var config = new Config(new(), true);
        Task display = WatchCommand.DisplayAsync(new CommandOutput(console), source, new(), new FakeKeys(), time, TestContext.Current.CancellationToken, config);
        await WaitForAsync(() => { time.Advance(TimeSpan.FromMilliseconds(200)); return console.Output.Contains("BuildPane", StringComparison.Ordinal); });
        Assert.False(display.IsCompleted);
        source.Complete(null, false);
        await display.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        var local = new FakeSource(DashboardMode.Local);
        await Assert.ThrowsAsync<ConfigException>(() => WatchCommand.DisplayAsync(new CommandOutput(console), local, new(), new FakeKeys(), time, TestContext.Current.CancellationToken, config));
    }

    [Fact]
    public async Task Dashboard_quits_attached_without_sending_shutdown_and_streams_plain_text()
    {
        var source = new FakeSource(DashboardMode.Attached);
        var console = new LiveConsole(80, 24);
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
        var console = new LiveConsole(80, 24);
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

    [Fact]
    public async Task Dashboard_without_changes_is_drawn_once_a_second_and_at_once_after_a_key()
    {
        var source = new FakeSource(DashboardMode.Attached);
        var console = new LiveConsole(80, 24);
        var keys = new FakeKeys();
        var time = new FakeTimeProvider(Now);
        Task<string?> running = new DashboardApp(console, source, keys, time).RunAsync(TestContext.Current.CancellationToken);
        async Task<bool> DrawnAsync(int ticks)
        {
            int before = console.Output.Length;
            for (int tick = 0; tick < ticks; tick++)
            {
                time.Advance(TimeSpan.FromMilliseconds(200));
                await Task.Delay(30, TestContext.Current.CancellationToken);
            }
            return console.Output.Length > before;
        }
        await DrawnAsync(5);
        await DrawnAsync(5);
        Assert.True(await DrawnAsync(5));
        Assert.False(await DrawnAsync(4));
        keys.Add('?');
        Assert.True(await DrawnAsync(1));
        Assert.False(await DrawnAsync(4));
        Assert.True(await DrawnAsync(1));
        keys.Add('q');
        await DrawnAsync(1);
        Assert.Null(await running.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Quiet_open_log_stream_does_not_prevent_plain_completion()
    {
        var source = new FakeSource(DashboardMode.Local);
        using var writer = new StringWriter(CultureInfo.InvariantCulture);
        Task<string?> running = new PlainTextStreamer(writer, source, false).RunAsync(TestContext.Current.CancellationToken);
        source.Complete("daemon stopped", false);
        Assert.Equal("daemon stopped", await running.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Dashboard_command_failures_and_log_failures_are_visible_without_hiding_completion()
    {
        var source = new FakeSource(DashboardMode.Attached);
        source.LogFailure = new IOException("log failed");
        source.CommandFailure = new BuildPaneException("connection lost");
        var console = new LiveConsole(80, 24);
        var keys = new FakeKeys('r');
        var time = new FakeTimeProvider(Now);
        Task<string?> running = new DashboardApp(console, source, keys, time).RunAsync(TestContext.Current.CancellationToken);
        for (int index = 0; index < 3; index++) time.Advance(TimeSpan.FromMilliseconds(200));
        await Task.Delay(50, TestContext.Current.CancellationToken);
        source.Complete("daemon stopped", false);
        Assert.Equal("daemon stopped", await running.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        Assert.Contains("log failed", console.Output);
        var commandSource = new FakeSource(DashboardMode.Attached) { CommandFailure = new BuildPaneException("connection lost") };
        var commandConsole = new LiveConsole(80, 24);
        var commandKeys = new FakeKeys('r');
        var commandTime = new FakeTimeProvider(Now);
        Task<string?> commandRunning = new DashboardApp(commandConsole, commandSource, commandKeys, commandTime).RunAsync(TestContext.Current.CancellationToken);
        commandTime.Advance(TimeSpan.FromMilliseconds(200));
        await Task.Delay(50, TestContext.Current.CancellationToken);
        commandSource.Complete("done", false);
        Assert.Equal("done", await commandRunning.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        Assert.Contains("connection lost", commandConsole.Output);
    }

    [Fact]
    public async Task Local_quit_keeps_polling_and_rejected_shutdown_can_be_retried()
    {
        var source = new FakeSource(DashboardMode.Local);
        source.RejectShutdown = true;
        var console = new LiveConsole(80, 24);
        var keys = new FakeKeys('q');
        var time = new FakeTimeProvider(Now);
        Task<string?> running = new DashboardApp(console, source, keys, time).RunAsync(TestContext.Current.CancellationToken);
        time.Advance(TimeSpan.FromMilliseconds(200));
        time.Advance(TimeSpan.FromMilliseconds(200));
        await Task.Delay(50, TestContext.Current.CancellationToken);
        Assert.False(running.IsCompleted);
        Assert.Contains("rejected", console.Output);
        Assert.Contains(source.Commands, command => command.Kind == DashboardCommandKind.Shutdown);
        source.RejectShutdown = false;
        keys.Add('q');
        time.Advance(TimeSpan.FromMilliseconds(200));
        await Task.Delay(50, TestContext.Current.CancellationToken);
        source.Complete("done", false);
        Assert.Equal("done", await running.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        Assert.Equal(2, source.Commands.Count(command => command.Kind == DashboardCommandKind.Shutdown && command.StopMode == StopMode.Drain));
    }

    [Fact]
    public async Task Repeated_local_quit_only_drains_even_across_polls()
    {
        var source = new FakeSource(DashboardMode.Local);
        var console = new LiveConsole(80, 24);
        var keys = new FakeKeys('q', 'q');
        var time = new FakeTimeProvider(Now);
        Task<string?> running = new DashboardApp(console, source, keys, time).RunAsync(TestContext.Current.CancellationToken);
        time.Advance(TimeSpan.FromMilliseconds(200));
        await WaitForAsync(() => source.Commands.Count > 0);
        keys.Add('q');
        time.Advance(TimeSpan.FromMilliseconds(200));
        await Task.Delay(50, TestContext.Current.CancellationToken);
        Assert.Equal(new DashboardCommand(DashboardCommandKind.Shutdown), Assert.Single(source.Commands));
        Assert.Contains("Draining", console.Output);
        source.Complete("done", false);
        Assert.Equal("done", await running.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Rejected_force_cannot_erase_an_accepted_drain_or_trigger_later_force()
    {
        var source = new FakeSource(DashboardMode.Local) { RejectForceShutdown = true };
        var console = new LiveConsole(80, 24);
        var keys = new FakeKeys('q');
        var time = new FakeTimeProvider(Now);
        Task<string?> running = new DashboardApp(console, source, keys, time).RunAsync(TestContext.Current.CancellationToken);
        time.Advance(TimeSpan.FromMilliseconds(200));
        await WaitForAsync(() => source.Commands.Count == 1);
        keys.Add('q');
        time.Advance(TimeSpan.FromMilliseconds(200));
        await Task.Delay(50, TestContext.Current.CancellationToken);
        keys.Add('q');
        time.Advance(TimeSpan.FromMilliseconds(200));
        await Task.Delay(50, TestContext.Current.CancellationToken);
        keys.Add('q');
        time.Advance(TimeSpan.FromMilliseconds(200));
        await Task.Delay(50, TestContext.Current.CancellationToken);
        Assert.Equal(new DashboardCommand(DashboardCommandKind.Shutdown), Assert.Single(source.Commands));
        Assert.DoesNotContain("force rejected", console.Output);
        Assert.Contains("Draining", console.Output);
        source.Complete("done", false);
        Assert.Equal("done", await running.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Failing_restart_is_visible_during_drain_and_drain_notice_returns()
    {
        var source = new FakeSource(DashboardMode.Local);
        var console = new LiveConsole(80, 24);
        var keys = new FakeKeys('q');
        var time = new FakeTimeProvider(Now);
        Task<string?> running = new DashboardApp(console, source, keys, time).RunAsync(TestContext.Current.CancellationToken);
        time.Advance(TimeSpan.FromMilliseconds(200));
        await WaitForAsync(() => source.Commands.Count == 1);
        source.CommandFailure = new BuildPaneException("RESTARTFAILED");
        keys.Add('r');
        time.Advance(TimeSpan.FromMilliseconds(200));
        await WaitForAsync(() => source.Commands.Count == 2);
        time.Advance(TimeSpan.FromMilliseconds(200));
        await Task.Delay(50, TestContext.Current.CancellationToken);
        Assert.Contains("RESTARTFAILED", console.Output);
        Assert.DoesNotContain("force rejected", console.Output);
        source.Complete("done", false);
        Assert.Equal("done", await running.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));

        var view = new DashboardViewState();
        view.SetPersistentNotice("DRAIN");
        view.SetNotice("RESTARTFAILED");
        Assert.Contains("RESTARTFAILED", Frame(Snapshot("idle"), view, 80, 24, Now));
        Assert.Contains("RESTARTFAILED", Frame(Snapshot("idle"), view, 80, 24, Now.AddSeconds(4)));
        Assert.Contains("DRAIN", Frame(Snapshot("idle"), view, 80, 24, Now.AddSeconds(6)));
    }

    [Theory]
    [InlineData(80, 24)]
    [InlineData(100, 30)]
    [InlineData(120, 40)]
    [InlineData(160, 45)]
    public void Notice_is_reserved_with_twelve_steps_and_overlays(int width, int height)
    {
        DashboardSnapshot snapshot = Snapshot("building");
        RunnerState runner = snapshot.Runners[0];
        JobExecution job = runner.CurrentJob!;
        job = job with { Steps = Enumerable.Range(1, 12).Select(index => new JobStep(index, $"Step {index}", StepStatus.Running, Now)).ToArray() };
        snapshot = snapshot with { Runners = [runner with { CurrentJob = job }] };
        foreach (string overlay in new[] { "none", "history", "help" })
        {
            var view = new DashboardViewState();
            view.SetNotice("NOTICE-123");
            if (overlay == "history") view.ToggleHistory();
            if (overlay == "help") view.ToggleHelp();
            Assert.Contains("NOTICE-123", Frame(snapshot, view, width, height));
        }
    }

    [Fact]
    public void A_paused_runner_is_shown_as_paused_not_offline()
    {
        DashboardSnapshot snapshot = Snapshot("idle");
        string output = Frame(snapshot with { Runners = [snapshot.Runners[0] with { Status = RunnerStatus.Paused }] }, new(), 160, 45);
        Assert.Contains("‖ Paused", output);
        Assert.Contains("0 offline  1 paused", output);
        Assert.DoesNotContain("paused", Frame(snapshot, new(), 160, 45));
    }

    [Fact]
    public void Every_runner_status_has_a_badge()
    {
        foreach (RunnerStatus status in Enum.GetValues<RunnerStatus>())
        {
            DashboardSnapshot snapshot = Snapshot("idle");
            snapshot = snapshot with { Runners = [snapshot.Runners[0] with { Status = status }] };
            string output = Frame(snapshot, new(), 160, 45);
            Assert.DoesNotContain("No runners", output);
        }
        Assert.Contains("No runners", Frame(Snapshot("idle") with { Runners = [] }, new(), 160, 45));
    }

    [Fact]
    public void Notice_expires_and_can_be_replaced()
    {
        var view = new DashboardViewState();
        view.SetNotice("notice-first");
        Frame(Snapshot("idle"), view, 80, 24, Now);
        Assert.Contains("notice-first", Frame(Snapshot("idle"), view, 80, 24, Now.AddSeconds(4)));
        Assert.DoesNotContain("notice-first", Frame(Snapshot("idle"), view, 80, 24, Now.AddSeconds(6)));
        view.SetPersistentNotice("persistent");
        Assert.Contains("persistent", Frame(Snapshot("idle"), view, 80, 24, Now.AddMinutes(1)));
    }

    private static string Frame(DashboardSnapshot snapshot, DashboardViewState view, int width, int height, DateTimeOffset? now = null)
    {
        var console = new TestConsole().Width(width).Height(height).SupportsUnicode(true);
        console.Write(DashboardView.Render(snapshot, view, width, height, now ?? Now));
        return console.Output.Replace("\r\n", "\n", StringComparison.Ordinal);
    }

    private static Color? ElapsedColor(DashboardSnapshot snapshot)
    {
        var console = new TestConsole().Width(160).Height(45);
        var options = RenderOptions.Create(console, console.Profile.Capabilities);
        return ((IRenderable)BuildPane.Cli.Dashboard.Panes.JobPane.Render(snapshot, new(), 25, false, 160)).Render(options, 160)
            .First(segment => segment.Text.Contains("02:00", StringComparison.Ordinal) && segment.Style.Foreground != Color.Grey).Style.Foreground;
    }

    private static async Task WaitForAsync(Func<bool> condition)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        while (!condition()) await Task.Delay(10, timeout.Token);
    }

    private static DashboardSnapshot Snapshot(string scenario)
    {
        var job = new JobExecution
        {
            Id = Guid.Parse("11111111-1111-1111-1111-111111111111"), RunnerId = "first", JobName = "build [red]safe[/]",
            Repository = "octo/api", Workflow = "CI", Branch = "feature/[green]safe[/]", CommitSha = "abcdef12345678",
            Actor = "octocat", StartedAt = Now.AddMinutes(-1),
            Steps = [
                new JobStep(1, "Checkout", StepStatus.Succeeded, Now.AddSeconds(-55), Now.AddSeconds(-50)),
                new JobStep(2, "Restore dependencies", StepStatus.Succeeded, Now.AddSeconds(-49), Now.AddSeconds(-40)),
                new JobStep(3, "Build solution", StepStatus.Succeeded, Now.AddSeconds(-39), Now.AddSeconds(-31)),
                new JobStep(4, "Run tests", StepStatus.Running, Now.AddSeconds(-30)),
                new JobStep(5, "Upload reports", StepStatus.Skipped, Now.AddSeconds(-20), Now.AddSeconds(-20)),
                new JobStep(6, "Publish artifacts", StepStatus.Skipped, Now.AddSeconds(-19), Now.AddSeconds(-19)),
                new JobStep(7, "Cleanup", StepStatus.Skipped, Now.AddSeconds(-18), Now.AddSeconds(-18)),
                new JobStep(8, "Post job", StepStatus.Skipped, Now.AddSeconds(-17), Now.AddSeconds(-17)),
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
        var third = runner with { RunnerId = "third", Name = "third", Status = RunnerStatus.Faulted, CurrentJob = null };
        JobExecution[] recent = Enumerable.Range(0, 6).Select(index => job with
        {
            Id = new Guid(index + 1, 0, 0, new byte[8]), RunnerId = index % 2 == 0 ? "first" : "second",
            JobName = index % 2 == 0 ? "build" : "test", StartedAt = Now.AddMinutes(-11 - index * 8),
            CompletedAt = Now.AddMinutes(-10 - index * 8),
            Result = index == 1 ? JobResult.Failed : index == 4 ? JobResult.Canceled : JobResult.Succeeded,
        }).ToArray();
        return new DashboardSnapshot
        {
            CapturedAt = Now, StartedAt = Now.AddHours(-2), Version = "1.2.3", ProcessId = 42,
            Runners = scenario is "multi" or "history" or "building" ? [runner, second, third] : [runner],
            RecentRuns = recent,
            Host = new HostMetricsSnapshot
            {
                SampledAt = Now, CpuPercent = 91, MemoryUsedBytes = 12L * 1024 * 1024 * 1024, MemoryTotalBytes = 16L * 1024 * 1024 * 1024,
                Disks = [new DiskMetrics("_work", 8, 100, true)],
            },
            Totals = new RunHistorySummary { TotalRuns = 10, Succeeded = 8, Failed = 2, TotalDuration = TimeSpan.FromMinutes(6), BillableMinutesSaved = 6, LinuxEquivalentMinutesSaved = 123.45m },
        };
    }

    private static void PopulateLogs(DashboardViewState view)
    {
        string[] messages = [
            "Listening for Jobs", "Runner connected to GitHub", "Running job: build", "Preparing workflow directory",
            "Checking out octo/api", "Fetching refs and objects", "Restoring .NET dependencies", "Cache hit: nuget",
            "Building BuildPane.slnx", "Build succeeded: 0 warnings", "Starting test runner", "warning: retrying a flaky network test",
            "Test assembly: BuildPane.Tests", "Passed: 32 tests", "Uploading diagnostics", "Collecting test results",
            "Publishing artifacts", "error: optional artifact was not found", "Continuing job after warning",
            "Cleaning temporary output", "Runner heartbeat received", "Job still running", "Waiting for final step",
        ];
        for (int index = 1; index <= 24; index++)
        {
            string text = index == 24 ? "warning [bold]not markup[/] \u001b[31mred\u001b[0m" : messages[index - 1];
            view.Logs.Add(new LogEntry(index, Now, "first", LogSource.Stdout,
                index is 12 or 24 ? LogSeverity.Warning : index == 18 ? LogSeverity.Error : LogSeverity.Info, text));
        }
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
        private readonly Queue<ConsoleKeyInfo> queue = new(keys.Select(key => new ConsoleKeyInfo(key, (ConsoleKey)0, false, false, false)));
        public void Add(char key) => queue.Enqueue(new ConsoleKeyInfo(key, (ConsoleKey)0, false, false, false));
        public void Add(ConsoleKey key) => queue.Enqueue(Key(key));
        public bool TryReadKey(out ConsoleKeyInfo key)
        {
            key = queue.Count == 0 ? default : queue.Dequeue();
            return key.KeyChar != '\0' || key.Key != 0;
        }
    }

    private static ConsoleKeyInfo Key(ConsoleKey key) => new(key == ConsoleKey.R ? 'r' : '\0', key, false, false, false);

    private sealed class Config(BuildPaneConfig configuration, bool invalid = false) : IConfigStore
    {
        public Task<BuildPaneConfig> LoadAsync(CancellationToken cancellationToken = default) =>
            invalid ? Task.FromException<BuildPaneConfig>(new ConfigException("config.json", ["invalid"])) : Task.FromResult(configuration);
        public Task<BuildPaneConfig> UpdateAsync(Func<BuildPaneConfig, BuildPaneConfig> update, CancellationToken cancellationToken = default) => Task.FromResult(update(configuration));
    }

    private sealed class FakeSource(DashboardMode mode) : IDashboardSource
    {
        private readonly Channel<LogEntry> logs = Channel.CreateUnbounded<LogEntry>();
        private readonly TaskCompletionSource<string?> completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public List<DashboardCommand> Commands { get; } = [];
        public Exception? LogFailure { get; set; }
        public Exception? CommandFailure { get; set; }
        public bool RejectShutdown { get; set; }
        public bool RejectForceShutdown { get; set; }
        public DashboardMode Mode => mode;
        public DashboardSnapshot Snapshot { get; set; } = DashboardTests.Snapshot("idle");
        public DashboardSnapshot Current => Snapshot;
        public Task<string?> Completion => completion.Task;
        public void Add(LogEntry entry) => logs.Writer.TryWrite(entry);
        public void Complete(string? reason, bool closeLogs = true)
        {
            if (closeLogs) logs.Writer.TryComplete();
            completion.TrySetResult(reason);
        }
        public async IAsyncEnumerable<LogEntry> ReadLogsAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            if (LogFailure is not null) throw LogFailure;
            await foreach (LogEntry entry in logs.Reader.ReadAllAsync(cancellationToken))
            {
                yield return entry;
            }
        }
        public Task<DashboardCommandResult> SendAsync(DashboardCommand command, CancellationToken cancellationToken = default)
        {
            Commands.Add(command);
            if (command.Kind == DashboardCommandKind.Shutdown && RejectShutdown) return Task.FromResult(new DashboardCommandResult(false, "rejected"));
            if (command.Kind == DashboardCommandKind.Shutdown && command.StopMode == StopMode.CancelJobs && RejectForceShutdown)
                return Task.FromResult(new DashboardCommandResult(false, "force rejected"));
            if (CommandFailure is not null) throw CommandFailure;
            return Task.FromResult(new DashboardCommandResult(true));
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class History : IRunHistoryStore
    {
        internal IReadOnlyList<JobExecution> Jobs { get; set; } = [];
        internal RunHistoryQuery? Last { get; private set; }
        internal bool Hold { get; set; }
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task SaveAsync(JobExecution job, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public async Task<IReadOnlyList<JobExecution>> QueryAsync(RunHistoryQuery query, CancellationToken cancellationToken = default)
        {
            Last = query;
            if (query.Id is not null && Hold) await Release.Task.WaitAsync(cancellationToken);
            return query.Id is { } id ? Jobs.Where(job => job.Id == id).ToArray() : query.RunId is { } run ? Jobs.Where(job => job.RunId == run).ToArray() : Jobs;
        }
        public Task<RunHistorySummary> SummarizeAsync(RunHistoryQuery query, CancellationToken cancellationToken = default) => Task.FromResult(RunHistorySummary.Empty);
        public Task<TimeSpan?> AverageDurationAsync(string repository, string workflow, string jobKey, string jobName, CancellationToken cancellationToken = default) => Task.FromResult<TimeSpan?>(null);
        public Task<int> PruneAsync(DateTimeOffset olderThan, CancellationToken cancellationToken = default) => Task.FromResult(0);
    }

    private sealed class RerunGitHub : IGitHubClient
    {
        public Task<GitHubCliStatus> GetCliStatusAsync(string gitHubUrl, CancellationToken cancellationToken = default) => Task.FromResult(GitHubCliStatus.Authenticated);
        public Task<SecretValue> CreateRunnerTokenAsync(RunnerTokenKind kind, RunnerScope scope, string target, string gitHubUrl, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<RepositoryVisibility> GetVisibilityAsync(string repository, string gitHubUrl, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class RerunProcesses : IProcessRunner
    {
        internal int Calls { get; private set; }
        internal ProcessSpec? Spec { get; private set; }
        internal string? Failure { get; set; }
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Completed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<ProcessResult> RunAsync(ProcessSpec spec, TimeSpan timeout, CancellationToken cancellationToken = default)
        {
            Calls++; Spec = spec;
            await Release.Task.WaitAsync(cancellationToken);
            Completed.TrySetResult();
            return new(Failure is null ? 0 : 1, "", Failure ?? "");
        }
        public IManagedProcess Start(ProcessSpec spec) => throw new NotSupportedException();
        public int StartDetached(ProcessSpec spec) => throw new NotSupportedException();
    }
}
