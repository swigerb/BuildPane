using System.Diagnostics;
using BuildPane.Core.Abstractions;
using BuildPane.Core.Models;
using BuildPane.Core.Redaction;
using BuildPane.Platform.Processes;
using BuildPane.Runner.Supervision;
using Microsoft.Extensions.Time.Testing;

namespace BuildPane.Tests.Runner;

public sealed class JobProcessesTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 28, 12, 0, 0, TimeSpan.Zero);
    private readonly System system = new();
    private readonly FakeTimeProvider time = new(Now);
    private readonly JobExecution job = new() { Id = Guid.NewGuid(), RunnerId = "pc", JobName = "build", StartedAt = Now };
    private readonly JobProcesses processes;

    public JobProcessesTests() => processes = new(system, system, new SecretRedactor(), time);

    private RunnerState Runner => new() { RunnerId = "pc", Name = "pc", Target = "octo/api", Status = RunnerStatus.Busy, ChangedAt = Now, ProcessId = 1, CurrentJob = job };

    [Fact]
    public void Lists_the_tree_below_the_worker_without_the_runners_own_processes()
    {
        IReadOnlyList<JobProcess> found = processes.List(Runner, job.Id).Processes!;
        // 5 is older than its parent, so only the id was reused; 6 belongs to the listener, 9 to nobody here.
        Assert.Equal([(3, 0, "bash"), (4, 1, "cc"), (7, 0, "node")], found.Select(process => (process.Reference.Id, process.Depth, process.Name)));
        Assert.All(found, process => Assert.Null(process.CpuPercent));
        Assert.Equal(4096, found[0].MemoryBytes);
    }

    [Fact]
    public void Cpu_use_comes_from_two_samples()
    {
        processes.List(Runner, job.Id);
        time.Advance(TimeSpan.FromSeconds(2));
        system.All[4] = system.All[4] with { Cpu = system.All[4].Cpu + TimeSpan.FromSeconds(1) };
        JobProcess[] found = [.. processes.List(Runner, job.Id).Processes!];
        Assert.Equal(50d / Environment.ProcessorCount, found.Single(process => process.Name == "cc").CpuPercent!.Value, 6);
        Assert.Equal(0, found.Single(process => process.Name == "bash").CpuPercent);

        // A second dashboard that asks right after gets the same comparison instead of a meaningless one.
        time.Advance(TimeSpan.FromMilliseconds(100));
        Assert.True(processes.List(Runner, job.Id).Processes!.Single(process => process.Name == "cc").CpuPercent > 40d / Environment.ProcessorCount);
        time.Advance(TimeSpan.FromMinutes(10));
        Assert.All(processes.List(Runner, job.Id).Processes!, process => Assert.Null(process.CpuPercent));
    }

    [Fact]
    public void Command_lines_are_redacted_cleaned_and_shortened()
    {
        system.CommandLines[3] = "curl -H ghp_0123456789abcdefghijklmnopqrstuvwxyz\n\e[31m";
        system.CommandLines[4] = new string('x', JobProcesses.MaxCommandLine - 10) + " ghp_0123456789abcdefghijklmnopqrstuvwxyz";
        IReadOnlyList<JobProcess> found = processes.List(Runner, job.Id).Processes!;
        Assert.All(found, process => Assert.DoesNotContain("ghp_", process.CommandLine ?? ""));
        Assert.DoesNotContain(found[0].CommandLine!, char.IsControl);
        Assert.True(found[1].CommandLine!.Length <= JobProcesses.MaxCommandLine);
        Assert.DoesNotContain("ghp_", system.Describe(3)!.ToString());
    }

    [Fact]
    public void A_process_that_ends_while_it_is_listed_is_left_out()
    {
        system.Gone.Add(4);
        Assert.Equal([3, 7], processes.List(Runner, job.Id).Processes!.Select(process => process.Reference.Id));
    }

    [Fact]
    public void Ends_only_processes_of_the_job()
    {
        Assert.True(processes.End(Runner, job.Id, new(3, 102)).Accepted);
        Assert.Equal([3], system.Ended);
        // Listener, worker, the listener's helper, a stranger, a reused id and one that does not exist.
        foreach (ProcessReference other in new ProcessReference[] { new(1, 100), new(2, 101), new(6, 101), new(9, 10), new(5, 50), new(4, 1), new(77, 1) })
            Assert.False(processes.End(Runner, job.Id, other).Accepted, other.ToString());
        Assert.Equal([3], system.Ended);
        Assert.False(processes.End(Runner, job.Id, null).Accepted);
    }

    [Fact]
    public void Another_or_finished_job_is_refused()
    {
        foreach (RunnerState? runner in new[] { null, Runner with { CurrentJob = null }, Runner with { ProcessId = null }, Runner with { CurrentJob = job with { Id = Guid.NewGuid() } }, Runner with { CurrentJob = job with { CompletedAt = Now } } })
        {
            Assert.False(processes.List(runner, job.Id).Accepted);
            Assert.False(processes.End(runner, job.Id, new(3, 102)).Accepted);
        }
        Assert.Empty(system.Ended);
        system.Available = false;
        Assert.Contains("cannot be read", processes.List(Runner, job.Id).Message);
    }

    [Fact]
    public async Task Real_processes_are_described_and_ended_with_their_children()
    {
        var sampler = new ProcessSampler();
        var control = new ProcessControl(sampler);
        // A shell that waits for a child of its own.
        var info = OperatingSystem.IsWindows() ? new ProcessStartInfo("cmd.exe", ["/c", "ping -n 60 127.0.0.1 & rem marker-4711"]) : new ProcessStartInfo("/bin/sh", ["-c", "sleep 60; : marker-4711"]);
        info.RedirectStandardOutput = true;
        using Process shell = Process.Start(info)!;
        try
        {
            ProcessUsage child = default;
            for (int attempt = 0; attempt < 500 && child.Id == 0; attempt++)
            {
                await Task.Delay(20, TestContext.Current.CancellationToken);
                child = sampler.Sample()!.FirstOrDefault(process => process.ParentId == shell.Id && control.Describe(process.Id)?.Name.Contains(OperatingSystem.IsWindows() ? "ping" : "sleep", StringComparison.OrdinalIgnoreCase) == true);
            }
            Assert.NotEqual(0, child.Id);
            ProcessUsage parent = sampler.Sample()!.Single(process => process.Id == shell.Id);
            Assert.InRange(parent.StartedAt!.Value, DateTimeOffset.UtcNow.AddMinutes(-2), DateTimeOffset.UtcNow.AddSeconds(5));
            Assert.InRange(parent.Memory, 1, 1L << 32);
            Assert.Contains("marker-4711", control.Describe(shell.Id)!.CommandLine);
            Assert.DoesNotContain("PATH=", control.Describe(shell.Id)!.CommandLine);

            Assert.NotNull(control.EndTree(shell.Id, parent.Started - 1));
            Assert.False(shell.HasExited);
            Assert.Null(control.EndTree(shell.Id, parent.Started));
            await shell.WaitForExitAsync(TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            for (int attempt = 0; attempt < 500 && Running(); attempt++) await Task.Delay(20, TestContext.Current.CancellationToken);
            Assert.False(Running());
            Assert.NotNull(control.EndTree(shell.Id, parent.Started));

            // A container without an init process keeps ended orphans as zombies, which have no command line.
            bool Running() => sampler.Sample()!.Any(process => process.Id == child.Id && process.Started == child.Started) && control.Describe(child.Id)?.CommandLine is not null;
        }
        finally { if (!shell.HasExited) shell.Kill(true); }
    }

    [Fact]
    public void The_time_of_an_ended_child_counts_only_from_the_last_sample()
    {
        static TimeSpan S(double seconds) => TimeSpan.FromSeconds(seconds);
        ProcessUsage shell = new(1, 0, 1, S(1)), compiler = new(2, 1, 2, S(50), EndedCpu: S(10)), helper = new(3, 2, 3, S(5));
        var before = new ProcessTree([shell, compiler, helper]);
        // Everything below the shell ended after two more seconds of work.
        var after = new ProcessTree([shell with { Cpu = S(1.5), EndedCpu = S(67) }]);
        Assert.Equal(S(2.5), after.Used(after.Find(1)!.Value, before));
        // A child that started and ended between the samples counts in full.
        var brief = new ProcessTree([shell with { EndedCpu = S(3) }, compiler, helper]);
        Assert.Equal(S(3), brief.Used(brief.Find(1)!.Value, before));
        Assert.Equal(TimeSpan.Zero, brief.Used(brief.Find(2)!.Value, before));
        // The parent may not have collected the ended child yet.
        var waiting = new ProcessTree([shell]);
        Assert.Equal(TimeSpan.Zero, waiting.Used(waiting.Find(1)!.Value, before));
    }

    /// <summary>Listener 1 with worker 2 and helper 6; the job runs 3 with 4 below it, and 7.</summary>
    private sealed class System : IProcessSampler, IProcessControl
    {
        private static readonly Dictionary<int, string> Names = new() { [1] = "Runner.Listener", [2] = "Runner.Worker", [3] = "bash", [4] = "cc", [5] = "old", [6] = "conhost", [7] = "node", [9] = "browser" };
        internal Dictionary<int, ProcessUsage> All { get; } = new ProcessUsage[]
        {
            new(1, 0, 100, TimeSpan.Zero), new(2, 1, 101, TimeSpan.Zero), new(3, 2, 102, TimeSpan.Zero, 4096), new(4, 3, 103, TimeSpan.FromSeconds(9)),
            new(5, 3, 50, TimeSpan.Zero), new(6, 1, 101, TimeSpan.Zero), new(7, 2, 110, TimeSpan.Zero), new(9, 0, 10, TimeSpan.Zero),
        }.ToDictionary(process => process.Id);
        internal bool Available { get; set; } = true;
        internal Dictionary<int, string> CommandLines { get; } = [];
        internal HashSet<int> Gone { get; } = [];
        internal List<int> Ended { get; } = [];
        public IReadOnlyList<ProcessUsage>? Sample() => Available ? [.. All.Values] : null;
        public ProcessDescription? Describe(int id) => Gone.Contains(id) ? null : new(Names[id], CommandLines.GetValueOrDefault(id));
        public string? EndTree(int id, long started) { Ended.Add(id); return null; }
    }
}
