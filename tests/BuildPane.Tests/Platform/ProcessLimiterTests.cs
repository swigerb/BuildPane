using System.Diagnostics;
using System.Globalization;
using BuildPane.Core.Abstractions;
using BuildPane.Core.Models;
using BuildPane.Platform.Processes;
using BuildPane.Runner.Processes;

namespace BuildPane.Tests.Platform;

public sealed class ProcessLimiterTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    /// <summary>A shell with a child, which starts another one when it is told to.</summary>
    private static Process Shell()
    {
        var info = OperatingSystem.IsWindows() ? new ProcessStartInfo("powershell", ["-NoProfile", "-Command", "$a = Start-Process ping '-n 60 127.0.0.1' -NoNewWindow -PassThru; [Console]::In.ReadLine(); $b = Start-Process ping '-n 60 127.0.0.1' -NoNewWindow -PassThru; Start-Sleep 60"])
            : new ProcessStartInfo("sh", ["-c", "sleep 60 & read line; sleep 61 & wait"]);
        info.RedirectStandardInput = info.RedirectStandardOutput = true;
        return Process.Start(info)!;
    }

    private static async Task<ProcessUsage[]> TreeAsync(int root, int size)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        while (true)
        {
            IReadOnlyList<ProcessUsage> all = new ProcessSampler().Sample()!;
            // Windows can add a console host.
            ProcessUsage[] tree = [all.Single(process => process.Id == root), .. all.Where(process => process.ParentId == root && Name(process.Id) is "ping" or "sleep")];
            if (tree.Length == size) return tree;
            await Task.Delay(50, timeout.Token);
        }
    }

    private static string? Name(int id)
    {
        try { using Process process = Process.GetProcessById(id); return process.ProcessName.ToLowerInvariant(); }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException) { return null; }
    }

    private static string Priority(int id)
    {
        if (OperatingSystem.IsLinux()) return string.Join(' ', Directory.GetDirectories($"/proc/{id}/task").Select(task => File.ReadAllText(task + "/stat").Split(") ")[^1].Split(' ')[16]).Distinct());
        using Process process = Process.GetProcessById(id);
        return process.PriorityClass.ToString();
    }

    [Theory]
    [InlineData(JobPriority.Low)]
    [InlineData(JobPriority.Lowest)]
    public async Task Priority_reaches_children_from_before_and_after_and_no_one_else(JobPriority priority)
    {
        using Process shell = Shell();
        using var limiter = new ProcessLimiter(new ProcessRunner());
        string own = Priority(Environment.ProcessId);
        try
        {
            ProcessUsage[] tree = await TreeAsync(shell.Id, 2);
            Assert.Null(await limiter.LimitAsync(Guid.NewGuid(), tree, new() { Priority = priority }, Token));
            await shell.StandardInput.WriteLineAsync("go");
            tree = await TreeAsync(shell.Id, 3);
            string expected = OperatingSystem.IsLinux() ? priority == JobPriority.Low ? "10" : "19" : priority == JobPriority.Low ? "BelowNormal" : "Idle";
            // The runtime reads the nice value 19 of macOS as idle, and 10 as below normal, too.
            Assert.All(tree, process => Assert.Equal(expected, Priority(process.Id)));
            Assert.Equal(own, Priority(Environment.ProcessId));
        }
        finally { shell.Kill(true); }
    }

    [Fact]
    public async Task Windows_limits_the_processor_for_children_from_before_and_after()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows only.");
        using Process shell = Shell();
        using var limiter = new ProcessLimiter(new ProcessRunner());
        Guid job = Guid.NewGuid();
        try
        {
            ProcessUsage[] tree = await TreeAsync(shell.Id, 2);
            JobLimitSettings limits = new() { CpuPercent = 25 };
            Assert.Null(await limiter.LimitAsync(job, tree, limits, Token));
            Assert.Null(await limiter.LimitAsync(job, tree, limits, Token));
            await shell.StandardInput.WriteLineAsync("go");
            tree = await TreeAsync(shell.Id, 3);
            Assert.All(tree, process => Assert.True(limiter.Includes(job, process.Id)));
            Assert.False(limiter.Includes(job, Environment.ProcessId));
        }
        finally { shell.Kill(true); }
    }

    [Fact]
    public async Task Systemd_limits_the_processor_for_children_from_before_and_after()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "Linux only.");
        JobLimitSettings limits = new() { CpuPercent = 50, Priority = JobPriority.Low };
        using var limiter = new ProcessLimiter(new ProcessRunner());
        Assert.SkipWhen(limiter.Check(limits) is not null, "Needs systemd.");
        using Process shell = Shell();
        try
        {
            ProcessUsage[] tree = await TreeAsync(shell.Id, 2);
            string? problem = await limiter.LimitAsync(Guid.NewGuid(), tree, limits, Token);
            // CI has a session on purpose.
            if (Environment.GetEnvironmentVariable("BUILDPANE_TEST_SYSTEMD") is not null) Assert.Null(problem);
            Assert.SkipWhen(problem is not null, "Needs a session of systemd: " + problem);
            await shell.StandardInput.WriteLineAsync("go");
            tree = await TreeAsync(shell.Id, 3);
            string group = Assert.Single(tree.Select(process => File.ReadAllText($"/proc/{process.Id}/cgroup").Trim()[3..]).Distinct());
            Assert.Contains("buildpane-job-", group);
            Assert.Equal((50_000 * Environment.ProcessorCount).ToString(CultureInfo.InvariantCulture) + " 100000", File.ReadAllText($"/sys/fs/cgroup{group}/cpu.max").Trim());
            Assert.Equal("20", File.ReadAllText($"/sys/fs/cgroup{group}/cpu.weight").Trim());
        }
        finally { shell.Kill(true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Job_ends_with_a_service_that_crashes_and_a_stop_waits_for_it(bool crash)
    {
        Assert.SkipWhen(Environment.GetEnvironmentVariable("BUILDPANE_TEST_SYSTEMD") is null, "Needs a session of systemd, which CI provides.");
        var processes = new ProcessRunner();
        string unit = "buildpane-test-" + Guid.NewGuid().ToString("N") + ".service", stopped = Path.GetTempFileName();
        async Task<string> RunAsync(string program, params string[] arguments)
        {
            ProcessResult result = await processes.RunAsync(new(program, arguments), TimeSpan.FromSeconds(20), Token);
            Assert.True(result.ExitCode == 0, result.StandardError);
            return result.StandardOutput.Trim();
        }
        // Like the service of BuildPane: asked to stop, it waits for its job.
        await RunAsync("systemd-run", "--user", "--unit", unit, "-p", "KillMode=mixed", "-p", "Restart=on-failure", "-p", "RestartSec=30", "sh", "-c",
            $"sleep 300 & job=$!; trap 'sleep 2; kill -0 $job && echo waited > {stopped}; kill $job; exit 0' TERM; wait");
        try
        {
            int main = int.Parse(await RunAsync("systemctl", "--user", "show", unit, "-p", "MainPID", "--value"), CultureInfo.InvariantCulture);
            await TreeAsync(main, 2);
            ProcessUsage job = new ProcessSampler().Sample()!.Single(process => process.ParentId == main);
            using var limiter = new ProcessLimiter(processes);
            Assert.Null(await limiter.LimitAsync(Guid.NewGuid(), [job], new() { CpuPercent = 50 }, Token));
            Assert.Contains("buildpane-job-", File.ReadAllText($"/proc/{job.Id}/cgroup"));
            if (crash) await RunAsync("kill", "-9", main.ToString(CultureInfo.InvariantCulture));
            else await RunAsync("systemctl", "--user", "stop", unit);
            for (int attempt = 0; attempt < 100 && File.Exists($"/proc/{job.Id}/cgroup"); attempt++) await Task.Delay(100, Token);
            Assert.False(File.Exists($"/proc/{job.Id}/cgroup"));
            Assert.Equal(crash ? "" : "waited", File.ReadAllText(stopped).Trim());
        }
        finally
        {
            await processes.RunAsync(new("systemctl", ["--user", "stop", unit]), TimeSpan.FromSeconds(20), Token);
            File.Delete(stopped);
        }
    }

    [Theory]
    [InlineData("/user.slice/user-1000.slice/user@1000.service/app.slice/buildpane.service", false, "buildpane.service")]
    [InlineData("/user.slice/user-1000.slice/user@1000.service/app.slice/x.scope", false, null)]
    [InlineData("/user.slice/user-1000.slice/user@1000.service", false, null)]
    [InlineData("/system.slice/agent.service", false, null)]
    [InlineData("/system.slice/agent.service", true, "agent.service")]
    [InlineData("/", true, null)]
    public void Scope_is_bound_only_to_a_service_of_the_same_systemd(string group, bool system, string? service) =>
        Assert.Equal(service, ProcessLimiter.Service(group, system));

    [Fact]
    public void Scope_gets_the_share_of_all_processors()
    {
        Assert.Equal("StartTransientUnit ssa(sv)a(sa(sv)) x.scope fail 6 PIDs au 1 42 Description s BuildPane job CollectMode s inactive-or-failed Delegate b true CPUQuotaPerSecUSec t 2000000 CPUWeight t 1 0",
            string.Join(' ', ProcessLimiter.ScopeArguments("x.scope", 42, new() { CpuPercent = 25, Priority = JobPriority.Lowest }, 8)));
        Assert.Equal("StartTransientUnit ssa(sv)a(sa(sv)) x.scope fail 5 PIDs au 1 42 Description s BuildPane job CollectMode s inactive-or-failed Delegate b true CPUWeight t 20 0",
            string.Join(' ', ProcessLimiter.ScopeArguments("x.scope", 42, new() { CpuPercent = 100, Priority = JobPriority.Low }, 8)));
        Assert.EndsWith(" 7 PIDs au 1 42 Description s BuildPane job CollectMode s inactive-or-failed Delegate b true CPUWeight t 20 BindsTo as 1 b.service Before as 1 b.service 0",
            string.Join(' ', ProcessLimiter.ScopeArguments("x.scope", 42, new() { Priority = JobPriority.Low }, 8, "b.service")));
    }

    [Fact]
    public async Task A_missing_limit_is_told_but_a_priority_still_applies()
    {
        using var limiter = new ProcessLimiter(new ProcessRunner());
        JobLimitSettings limits = new() { CpuPercent = 50, Priority = JobPriority.Low };
        Assert.SkipWhen(limiter.Check(limits) is null, "The limit is possible here.");
        Assert.Null(limiter.Check(new() { Priority = JobPriority.Low }));
        using Process shell = Shell();
        try
        {
            ProcessUsage[] tree = await TreeAsync(shell.Id, 2);
            Assert.Contains("priority works", await limiter.LimitAsync(Guid.NewGuid(), tree, limits, Token));
            Assert.All(tree, process => Assert.NotEqual(Priority(Environment.ProcessId), Priority(process.Id)));
        }
        finally { shell.Kill(true); }
    }
}
