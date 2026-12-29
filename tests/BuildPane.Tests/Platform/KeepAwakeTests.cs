using System.ComponentModel;
using BuildPane.Core.Abstractions;
using BuildPane.Platform.Power;
using BuildPane.Runner.Processes;

namespace BuildPane.Tests.Platform;

public sealed class KeepAwakeTests
{
    [Fact]
    public async Task The_helper_runs_only_while_it_is_asked_for()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows needs no helper.");
        var processes = new Processes();
        using var awake = new KeepAwake(processes);
        Assert.Null(await awake.SetAsync(false));
        Assert.Empty(processes.Started);
        Assert.Null(await awake.SetAsync(true));
        Assert.Null(await awake.SetAsync(true));
        Pipe pipe = Assert.Single(processes.Started);
        Assert.False(pipe.Disposed);
        Assert.Null(await awake.SetAsync(false));
        Assert.True(pipe.Disposed);
        Assert.Null(await awake.SetAsync(true));
        Assert.Equal(2, processes.Started.Count);
        await awake.SetAsync(false);
    }

    [Fact]
    public async Task A_refusal_is_reported_once_and_a_missing_helper_is_not_an_error()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows needs no helper.");
        using var refused = new KeepAwake(new Processes { Error = "Access denied\n" });
        Assert.Equal("Access denied", await refused.SetAsync(true));
        Assert.Null(await refused.SetAsync(true));
        await refused.SetAsync(false);
        using var missing = new KeepAwake(new Processes { Missing = true });
        Assert.Null(await missing.SetAsync(true));
        Assert.Null(await missing.SetAsync(false));
    }

    [Fact]
    public void Choosing_sleep_is_never_blocked()
    {
        Assert.Contains("--what=idle", KeepAwake.Helper(false, true)!.Arguments);
        Assert.Equal(["-i", "cat"], KeepAwake.Helper(true, false)!.Arguments);
        Assert.Null(KeepAwake.Helper(false, false));
    }

    [Fact]
    public async Task Windows_knows_about_the_request_until_it_is_given_back()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Uses the power requests of Windows.");
        var processes = new ProcessRunner();
        async Task<string> RequestsAsync()
        {
            ProcessResult result = await processes.RunAsync(new("powercfg.exe", ["/requests"]), TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
            Assert.SkipUnless(result.ExitCode == 0, "Listing power requests needs an administrator.");
            return result.StandardOutput;
        }
        await RequestsAsync();
        using var awake = new KeepAwake(processes);
        Assert.Null(await awake.SetAsync(true));
        Assert.Contains("A GitHub Actions job is running", await RequestsAsync(), StringComparison.Ordinal);
        Assert.Null(await awake.SetAsync(false));
        Assert.DoesNotContain("A GitHub Actions job is running", await RequestsAsync(), StringComparison.Ordinal);
    }

    private sealed class Processes : IProcessRunner
    {
        internal List<Pipe> Started { get; } = [];
        internal string? Error { get; init; }
        internal bool Missing { get; init; }
        public IProcessPipe StartPipe(ProcessSpec spec)
        {
            if (Missing) throw new Win32Exception(2);
            var pipe = new Pipe(Error);
            Started.Add(pipe);
            return pipe;
        }
        public Task<ProcessResult> RunAsync(ProcessSpec spec, TimeSpan timeout, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IManagedProcess Start(ProcessSpec spec) => throw new NotSupportedException();
        public int StartDetached(ProcessSpec spec) => throw new NotSupportedException();
    }

    private sealed class Pipe(string? error) : IProcessPipe
    {
        internal bool Disposed { get; private set; }
        public Stream Input => Stream.Null;
        public Stream Output => Stream.Null;
        public Task<(int ExitCode, string Error)> Completion { get; } = error is null ? new TaskCompletionSource<(int, string)>().Task : Task.FromResult((1, error));
        public ValueTask DisposeAsync() { Disposed = true; return ValueTask.CompletedTask; }
    }
}
