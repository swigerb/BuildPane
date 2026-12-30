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

    [Fact]
    public void Scope_gets_the_share_of_all_processors()
    {
        Assert.Equal("StartTransientUnit ssa(sv)a(sa(sv)) x.scope fail 5 PIDs au 1 42 Description s BuildPane job CollectMode s inactive-or-failed CPUQuotaPerSecUSec t 2000000 CPUWeight t 1 0",
            string.Join(' ', ProcessLimiter.ScopeArguments("x.scope", 42, new() { CpuPercent = 25, Priority = JobPriority.Lowest }, 8)));
        Assert.Equal("StartTransientUnit ssa(sv)a(sa(sv)) x.scope fail 4 PIDs au 1 42 Description s BuildPane job CollectMode s inactive-or-failed CPUWeight t 20 0",
            string.Join(' ', ProcessLimiter.ScopeArguments("x.scope", 42, new() { CpuPercent = 100, Priority = JobPriority.Low }, 8)));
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
