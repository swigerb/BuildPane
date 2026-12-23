using BuildPane.Core.Abstractions;
using BuildPane.Runner.Processes;

namespace BuildPane.Tests.Runner;

public sealed class ProcessRunnerTests
{
    [Fact]
    public async Task Captures_arguments_and_environment_without_a_shell()
    {
        var runner = new ProcessRunner();
        string executable = OperatingSystem.IsWindows() ? "cmd.exe" : "/bin/sh";
        string[] arguments = OperatingSystem.IsWindows() ? ["/c", "echo %BUILDPANE_TEST%"] : ["-c", "echo \"$BUILDPANE_TEST\""];
        ProcessResult result = await runner.RunAsync(new(executable, arguments) { Environment = new Dictionary<string, string?> { ["BUILDPANE_TEST"] = "hello" } }, TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Assert.Equal(0, result.ExitCode);
        Assert.Equal("hello", result.StandardOutput.Trim());
    }

    [Fact]
    public async Task Managed_process_streams_and_completes()
    {
        var runner = new ProcessRunner();
        string executable = OperatingSystem.IsWindows() ? "cmd.exe" : "/bin/sh";
        string[] arguments = OperatingSystem.IsWindows() ? ["/c", "echo managed"] : ["-c", "echo managed"];
        await using IManagedProcess child = runner.Start(new(executable, arguments));
        List<string> lines = [];
        await foreach (ProcessOutputLine line in child.ReadOutputAsync(TestContext.Current.CancellationToken)) lines.Add(line.Text);
        Assert.Equal(0, await child.Completion.WaitAsync(TestContext.Current.CancellationToken));
        Assert.Contains("managed", lines);
    }
}
