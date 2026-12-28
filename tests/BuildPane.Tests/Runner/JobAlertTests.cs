using BuildPane.Core.Abstractions;
using BuildPane.Core.Configuration;
using BuildPane.Core.Models;
using BuildPane.Runner.Builds;
using BuildPane.Runner.Supervision;
using Microsoft.Extensions.Time.Testing;

namespace BuildPane.Tests.Runner;

public sealed class JobAlertTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 27, 20, 0, 0, TimeSpan.Zero);
    private static readonly GitHubRepository Api = Repository("octo/api");
    private static readonly string OperatingSystemLabel = RunnerLabels.Effective([])[1];

    [Fact]
    public void A_job_is_slow_past_the_multiple_of_its_usual_time()
    {
        var time = new FakeTimeProvider(Now);
        var watch = new JobWatch(new Processes());
        RunnerState runner = Busy() with { CurrentJob = Job() with { AverageDuration = TimeSpan.FromMinutes(4) } };
        time.Advance(TimeSpan.FromMinutes(8));
        Assert.Empty(watch.Update([runner], new(), time.GetUtcNow()));
        time.Advance(TimeSpan.FromSeconds(1));
        JobAlert alert = Assert.Single(watch.Update([runner], new(), time.GetUtcNow()));
        Assert.Equal((JobAlertKind.Slow, "pc", "Running for 8m, usually takes 4m", Now.AddMinutes(8)), (alert.Kind, alert.RunnerId, alert.Reason, alert.Since));
        Assert.Empty(watch.Update([runner], With(slow: 3), time.GetUtcNow()));
        Assert.Empty(watch.Update([runner], With(slow: 0), time.GetUtcNow()));
        Assert.Empty(watch.Update([runner with { CurrentJob = null }], new(), time.GetUtcNow()));
    }

    [Fact]
    public void Jobs_without_history_and_very_short_jobs_are_not_slow()
    {
        var watch = new JobWatch(new Processes());
        Assert.Empty(watch.Update([Busy()], With(stuck: 0), Now.AddHours(10)));
        RunnerState quick = Busy() with { CurrentJob = Job() with { AverageDuration = TimeSpan.FromSeconds(5) } };
        Assert.Empty(watch.Update([quick], new(), Now.AddSeconds(65)));
        Assert.Single(watch.Update([quick], new(), Now.AddSeconds(66)));
    }

    [Fact]
    public void A_silent_idle_job_is_stuck_after_the_configured_time_and_recovers()
    {
        var run = new Simulation();
        run.Advance(TimeSpan.FromMinutes(14.5));
        Assert.Empty(run.Alerts);
        run.Advance(TimeSpan.FromSeconds(40));
        JobAlert alert = Assert.Single(run.Alerts);
        Assert.Equal((JobAlertKind.Stuck, "pc", "buildpane watch"), (alert.Kind, alert.RunnerId, alert.Command));
        Assert.StartsWith("No new output and almost no CPU use for 15m", alert.Reason);

        run.Runner = run.Runner with { LastOutputAt = run.Time.GetUtcNow() };
        run.Advance(TimeSpan.FromSeconds(10));
        Assert.Empty(run.Alerts);
        run.Advance(TimeSpan.FromMinutes(14));
        Assert.Empty(run.Alerts);
        run.Advance(TimeSpan.FromMinutes(1));
        Assert.Single(run.Alerts);
    }

    [Fact]
    public void Output_without_cpu_or_cpu_without_output_is_not_stuck()
    {
        var printing = new Simulation { Step = run => run.Runner = run.Runner with { LastOutputAt = run.Time.GetUtcNow() } };
        printing.Advance(TimeSpan.FromHours(1));
        Assert.Empty(printing.Alerts);

        // The compiler is three levels below the listener and says nothing.
        var compiling = new Simulation { Step = run => run.Processes.Use(4, TimeSpan.FromSeconds(1)) };
        compiling.Advance(TimeSpan.FromHours(1));
        Assert.Empty(compiling.Alerts);
        compiling.Step = _ => { };
        compiling.Advance(TimeSpan.FromMinutes(16));
        Assert.Single(compiling.Alerts);
    }

    [Fact]
    public void Idle_noise_other_processes_and_reused_ids_do_not_count_as_work()
    {
        var run = new Simulation
        {
            Step = run =>
            {
                run.Processes.Use(2, TimeSpan.FromMilliseconds(50));
                run.Processes.Use(99, TimeSpan.FromSeconds(10));
                run.Processes.Use(98, TimeSpan.FromSeconds(10));
            },
        };
        run.Advance(TimeSpan.FromMinutes(16));
        Assert.Single(run.Alerts);
    }

    [Fact]
    public void Without_a_measurement_or_after_sleep_a_job_is_not_called_stuck()
    {
        var blind = new Simulation { Processes = { Available = false } };
        blind.Advance(TimeSpan.FromHours(1));
        Assert.Empty(blind.Alerts);

        var gone = new Simulation();
        gone.Runner = gone.Runner with { ProcessId = 12345 };
        gone.Advance(TimeSpan.FromHours(1));
        Assert.Empty(gone.Alerts);

        var asleep = new Simulation();
        asleep.Advance(TimeSpan.FromMinutes(1));
        asleep.Time.Advance(TimeSpan.FromHours(8));
        asleep.Update();
        Assert.Empty(asleep.Alerts);
        asleep.Advance(TimeSpan.FromMinutes(14));
        Assert.Empty(asleep.Alerts);

        var off = new Simulation { Settings = With(stuck: 0) };
        off.Advance(TimeSpan.FromHours(1));
        Assert.Empty(off.Alerts);
        Assert.InRange(off.Processes.Samples, 0, 1); // The first update runs before the settings are applied.
    }

    [Fact]
    public void A_stuck_job_is_not_also_reported_as_slow_and_the_next_job_starts_fresh()
    {
        var run = new Simulation();
        run.Runner = run.Runner with { CurrentJob = Job() with { AverageDuration = TimeSpan.FromMinutes(1) } };
        run.Advance(TimeSpan.FromMinutes(5));
        Assert.Equal(JobAlertKind.Slow, Assert.Single(run.Alerts).Kind);
        run.Advance(TimeSpan.FromMinutes(11));
        Assert.Equal(JobAlertKind.Stuck, Assert.Single(run.Alerts).Kind);
        run.Runner = run.Runner with { CurrentJob = Job() with { StartedAt = run.Time.GetUtcNow() } };
        run.Advance(TimeSpan.FromMinutes(14));
        Assert.Empty(run.Alerts);
    }

    [Fact]
    public void A_queued_job_waits_too_long_only_for_a_listening_runner_with_its_labels()
    {
        BuildTargets targets = Targets(Runner("pc", "octo/api", "gpu"));
        WorkflowJob job = Queued(Now, "Self-Hosted", OperatingSystemLabel.ToUpperInvariant(), "GPU");
        RunnerState listening = Busy() with { CurrentJob = null, Status = RunnerStatus.Listening, ChangedAt = Now.AddHours(-1) };
        Assert.Empty(QueueWatch.Check([job], targets, [listening], Now.AddMinutes(10).AddSeconds(-1)));
        JobAlert alert = Assert.Single(QueueWatch.Check([job], targets, [listening], Now.AddMinutes(10)));
        Assert.Equal((JobAlertKind.Waiting, "pc", "octo/api", "Queued for 10m although pc is listening", "buildpane doctor"), (alert.Kind, alert.RunnerId, alert.Repository, alert.Reason, alert.Command));

        Assert.Empty(QueueWatch.Check([job], targets, [listening with { Status = RunnerStatus.Busy }], Now.AddHours(1)));
        Assert.Empty(QueueWatch.Check([job], targets, [], Now.AddHours(1)));
        // The runner has only just become free.
        Assert.Empty(QueueWatch.Check([job], targets, [listening with { ChangedAt = Now.AddMinutes(55) }], Now.AddHours(1)));
        Assert.Empty(QueueWatch.Check([job], targets with { Alerts = new() { WaitingMinutes = 0 } }, [listening], Now.AddHours(1)));
        Assert.Empty(QueueWatch.Check([job with { State = BuildState.Waiting }], targets, [listening], Now.AddHours(1)));
    }

    [Fact]
    public void A_queued_job_without_a_matching_runner_is_reported()
    {
        BuildTargets targets = Targets(Runner("pc", "octo/api", "gpu"), Runner("web", "octo/web", "tpu"));
        JobAlert alert = Assert.Single(QueueWatch.Check([Queued(Now, "self-hosted", "tpu")], targets, [], Now.AddMinutes(10)));
        Assert.Equal((JobAlertKind.NoMatchingRunner, null, "buildpane runner add"), (alert.Kind, alert.RunnerId, alert.Command));
        Assert.Equal("Queued for 10m; no runner here serves octo/api with the labels self-hosted, tpu", alert.Reason);
        Assert.Empty(QueueWatch.Check([Queued(Now, "self-hosted", "tpu")], targets, [], Now.AddMinutes(9)));
        Assert.Empty(QueueWatch.Check([Queued(Now, "self-hosted", "tpu") with { Repository = Repository("octo/web") }], targets, [], Now.AddMinutes(20)));
        Assert.Empty(QueueWatch.Check([Queued(Now)], targets, [], Now.AddHours(1)));
    }

    [Theory]
    [InlineData("ubuntu-latest", true)]
    [InlineData("Ubuntu-24.04-arm", true)]
    [InlineData("ubuntu-slim", true)]
    [InlineData("windows-2025", true)]
    [InlineData("macos-15-intel", true)]
    [InlineData("macos-latest-xlarge", true)]
    [InlineData("windows-gpu", false)]
    [InlineData("my-ubuntu-latest", false)]
    [InlineData("gpu", false)]
    public void Hosted_labels_never_raise_an_alert(string label, bool hosted)
    {
        Assert.Equal(hosted, QueueWatch.IsHosted([label]));
        Assert.False(QueueWatch.IsHosted(["self-hosted", label]));
        Assert.Equal(hosted ? 0 : 1, QueueWatch.Check([Queued(Now, label)], Targets(Runner("pc", "octo/api")), [], Now.AddDays(1)).Count);
    }

    [Theory]
    [InlineData(0, 0, 0, true)]
    [InlineData(1.5, 1, 1, true)]
    [InlineData(0.5, 1, 1, false)]
    [InlineData(double.NaN, 1, 1, false)]
    [InlineData(2, -1, 1, false)]
    [InlineData(2, 1, int.MaxValue, false)]
    public void Settings_are_validated(double slow, int stuck, int waiting, bool valid) =>
        Assert.Equal(valid, ConfigValidator.Validate(new() { Settings = new() { Alerts = new() { SlowMultiplier = slow, StuckMinutes = stuck, WaitingMinutes = waiting } } }).Count == 0);

    private static BuildPaneSettings With(double slow = 2, int stuck = 15) => new() { Alerts = new() { SlowMultiplier = slow, StuckMinutes = stuck } };
    private static BuildTargets Targets(params RunnerProfile[] runners) => new([Api], runners);
    private static GitHubRepository Repository(string name) => GitHubRepository.TryParse(name, out GitHubRepository? repository) ? repository : throw new ArgumentException(name);
    private static RunnerProfile Runner(string id, string target, params string[] labels) => new() { Id = id, Name = id, Scope = RunnerScope.Repository, Target = target, InstallDirectory = Path.GetFullPath("/r/" + id), Labels = labels };
    private static WorkflowJob Queued(DateTimeOffset created, params string[] labels) => new() { Id = 1, RunId = 1, Repository = Api, Name = "build", State = BuildState.Queued, CreatedAt = created, Labels = labels };
    private static JobExecution Job() => new() { Id = Guid.NewGuid(), RunnerId = "pc", JobName = "build", Repository = "octo/api", StartedAt = Now };
    private static RunnerState Busy() => new() { RunnerId = "pc", Name = "pc", Target = "octo/api", Status = RunnerStatus.Busy, ChangedAt = Now, ProcessId = 1, CurrentJob = Job() };

    /// <summary>A job that is updated every ten seconds, as the dashboard source does.</summary>
    private sealed class Simulation
    {
        private readonly JobWatch watch;
        internal Simulation() { watch = new(Processes); Update(); }
        internal FakeTimeProvider Time { get; } = new(Now);
        internal Processes Processes { get; } = new();
        internal RunnerState Runner { get; set; } = Busy();
        internal BuildPaneSettings Settings { get; init; } = new();
        internal Action<Simulation> Step { get; set; } = _ => { };
        internal IReadOnlyList<JobAlert> Alerts { get; private set; } = [];
        internal void Update() => Alerts = watch.Update([Runner], Settings, Time.GetUtcNow());
        internal void Advance(TimeSpan by)
        {
            for (DateTimeOffset end = Time.GetUtcNow() + by; Time.GetUtcNow() < end;)
            {
                Time.Advance(TimeSpan.FromSeconds(10));
                Step(this);
                Update();
            }
        }
    }

    /// <summary>Listener 1, worker 2, shell 3 and compiler 4, plus an unrelated process and one whose parent id was reused.</summary>
    private sealed class Processes : IProcessSampler
    {
        private readonly Dictionary<int, ProcessUsage> all = new[]
        {
            new ProcessUsage(1, 0, 100, TimeSpan.Zero), new ProcessUsage(2, 1, 101, TimeSpan.Zero), new ProcessUsage(3, 2, 102, TimeSpan.Zero),
            new ProcessUsage(4, 3, 103, TimeSpan.Zero), new ProcessUsage(99, 0, 50, TimeSpan.Zero), new ProcessUsage(98, 3, 60, TimeSpan.Zero),
        }.ToDictionary(process => process.Id);
        internal bool Available { get; set; } = true;
        internal int Samples { get; private set; }
        internal void Use(int id, TimeSpan cpu) => all[id] = all[id] with { Cpu = all[id].Cpu + cpu };
        public IReadOnlyList<ProcessUsage>? Sample() { Samples++; return Available ? all.Values.ToArray() : null; }
    }
}
