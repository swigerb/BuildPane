using System.Diagnostics;

namespace BuildPane.Tests.Integration;

public sealed class FakeListenerTests
{
    [Theory]
    [InlineData("registration-lost", 0, "The runner no longer exists on the server. Cleaning up local configuration.")]
    [InlineData("registration-create-failed", 1, "Failed to create a session")]
    [InlineData("retry", 2, "Simulated retryable")]
    [InlineData("crash", 42, "Simulated listener crash")]
    [InlineData("update", 3, "Runner update in progress")]
    [InlineData("ephemeral", 0, "completed with result: Succeeded")]
    public async Task Scenarios_have_real_exit_codes_and_streams(string scenario, int expected, string message)
    {
        string executable = Path.Combine(AppContext.BaseDirectory, "BuildPane.FakeListener" + (OperatingSystem.IsWindows() ? ".exe" : ""));
        using var process = Start(executable, ["run", "--scenario", scenario]);
        Task<string> stdout = process.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
        Task<string> stderr = process.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
        await process.WaitForExitAsync(TestContext.Current.CancellationToken);
        Assert.Equal(expected, process.ExitCode);
        if (scenario.StartsWith("registration", StringComparison.Ordinal))
        {
            Assert.Contains(message, await stderr);
            Assert.DoesNotContain(message, await stdout);
            if (scenario == "registration-create-failed")
            {
                Assert.DoesNotContain("Listening for Jobs", await stdout);
                Assert.DoesNotContain("Listening for Jobs", await stderr);
            }
        }
        else Assert.Contains(message, await stdout);
    }

    [Fact]
    public async Task Reconnect_error_goes_to_stderr_and_reconnected_goes_to_stdout()
    {
        string executable = Path.Combine(AppContext.BaseDirectory, "BuildPane.FakeListener" + (OperatingSystem.IsWindows() ? ".exe" : ""));
        string root = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        using var child = Start(executable, ["run", "--scenario", "reconnect", "--state-directory", root]);
        try
        {
            Task<string> stdout = child.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
            Task<string> stderr = child.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
            await WaitForFileAsync(Path.Combine(root, "reconnected"), TestContext.Current.CancellationToken);
            child.Kill(true);
            await child.WaitForExitAsync(TestContext.Current.CancellationToken);
            Assert.Contains("Runner reconnected.", await stdout);
            Assert.DoesNotContain("Runner connect error", await stdout);
            Assert.Contains("Runner connect error", await stderr);
            Assert.DoesNotContain("Runner reconnected.", await stderr);
        }
        finally
        {
            if (!child.HasExited) child.Kill(true);
            await child.WaitForExitAsync(TestContext.Current.CancellationToken);
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task Persistent_listener_stays_alive_after_job_and_accepts_second_job()
    {
        string executable = Path.Combine(AppContext.BaseDirectory, "BuildPane.FakeListener" + (OperatingSystem.IsWindows() ? ".exe" : ""));
        string root = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            string state = Path.Combine(root, "state");
            string second = Path.Combine(root, "second");
            using var child = Start(executable, ["run", "--scenario", "success", "--state-directory", state, "--second-file", second]);
            try
            {
                Task<string> read = child.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
                await WaitForFileAsync(Path.Combine(state, "completed"), TestContext.Current.CancellationToken);
                Assert.False(child.HasExited);
                File.WriteAllText(second, "");
                await WaitForFileAsync(Path.Combine(state, "second-started"), TestContext.Current.CancellationToken);
                child.Kill(true);
                await child.WaitForExitAsync(TestContext.Current.CancellationToken);
                await read;
            }
            finally
            {
                if (!child.HasExited) child.Kill(true);
                await child.WaitForExitAsync(TestContext.Current.CancellationToken);
            }
        }
        finally { Directory.Delete(root, true); }
    }

    private static async Task WaitForFileAsync(string path, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        while (!File.Exists(path)) await Task.Delay(25, timeout.Token);
    }

    private static Process Start(string executable, string[] arguments)
    {
        var info = new ProcessStartInfo(executable) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (string argument in arguments) info.ArgumentList.Add(argument);
        return Process.Start(info)!;
    }
}
