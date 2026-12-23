using System.Reflection;
using System.Threading.Channels;
using BuildPane.Core.Abstractions;
using BuildPane.Core.Configuration;
using BuildPane.Core.History;
using BuildPane.Core.Logging;
using BuildPane.Core.Models;
using BuildPane.Core.Redaction;
using BuildPane.Runner.Diagnostics;
using BuildPane.Runner.Hooks;
using BuildPane.Runner.Supervision;

namespace BuildPane.Tests.Runner;

public sealed class RunnerSupervisorTests
{
    internal static SupervisorServices Services(IAppPaths paths)
    {
        var redactor = new SecretRedactor();
        return new(Fake<IProcessRunner>(), new DiagnosticsParser(), new DiagnosticsTailer(new DiagnosticsParser(), TimeProvider.System), new HookEventReader(paths, TimeProvider.System),
            Fake<IRunnerRegistrar>(), Fake<IGitHubClient>(), new SqliteRunHistoryStore(paths), new MinutesEstimator(), new LogHub(redactor, TimeProvider.System), redactor, new SupervisorLock(paths), paths, TimeProvider.System);
    }

    [Fact]
    public async Task Exit_code_seven_faults_and_recommends_update()
    {
        string root = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        try
        {
            var paths = new AppPaths(root);
            var redactor = new SecretRedactor();
            var processes = new Processes();
            var services = new SupervisorServices(processes, new DiagnosticsParser(), new DiagnosticsTailer(new DiagnosticsParser(), TimeProvider.System),
                new HookEventReader(paths, TimeProvider.System), Fake<IRunnerRegistrar>(), Fake<IGitHubClient>(), new SqliteRunHistoryStore(paths),
                new MinutesEstimator(), new LogHub(redactor, TimeProvider.System), redactor, new SupervisorLock(paths), paths, TimeProvider.System);
            var profile = new RunnerProfile { Id = "r", Name = "R", Scope = RunnerScope.Repository, Target = "o/r", InstallDirectory = Path.Combine(root, "r") };
            Directory.CreateDirectory(profile.InstallDirectory);
            await using var supervisor = new RunnerSupervisor(profile, new(), services);
            await supervisor.StartAsync(TestContext.Current.CancellationToken);
            await processes.Process.Completion.WaitAsync(TestContext.Current.CancellationToken);
            for (int i = 0; i < 100 && supervisor.State.Status != RunnerStatus.Faulted; i++) await Task.Delay(10, TestContext.Current.CancellationToken);
            Assert.Equal(RunnerStatus.Faulted, supervisor.State.Status);
            Assert.Contains("runner update", supervisor.State.Message);
            Assert.Equal("1", processes.Spec!.Environment["ACTIONS_RUNNER_RETURN_VERSION_DEPRECATED_EXIT_CODE"]);
            Assert.True(processes.Spec.Environment.ContainsKey("GH_TOKEN"));
            Assert.Null(processes.Spec.Environment["GH_TOKEN"]);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Registration_loss_overrides_zero_exit_and_repeated_listening_does_not_leave_busy()
        {
            string root = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
            try
            {
                var paths = new AppPaths(root);
                var redactor = new SecretRedactor();
                RunnerSupervisor? observed = null;
                var processes = new Processes(new Child(0, ["Listening for Jobs", "Running job: build", "Listening for Jobs", "The runner no longer exists on the server. Cleaning up local configuration."],
                    line => { if (line.Contains("no longer exists", StringComparison.Ordinal)) Assert.Equal(RunnerStatus.Busy, observed!.State.Status); }));
                var services = new SupervisorServices(processes, new DiagnosticsParser(), new DiagnosticsTailer(new DiagnosticsParser(), TimeProvider.System),
                    new HookEventReader(paths, TimeProvider.System), Fake<IRunnerRegistrar>(), Fake<IGitHubClient>(), new SqliteRunHistoryStore(paths),
                    new MinutesEstimator(), new LogHub(redactor, TimeProvider.System), redactor, new SupervisorLock(paths), paths, TimeProvider.System);
                var profile = new RunnerProfile { Id = "r", Name = "R", Scope = RunnerScope.Repository, Target = "o/r", InstallDirectory = Path.Combine(root, "r") };
                Directory.CreateDirectory(profile.InstallDirectory);
                await using var supervisor = new RunnerSupervisor(profile, new(), services);
                observed = supervisor;
                await supervisor.StartAsync(TestContext.Current.CancellationToken);
                await processes.Process.Completion.WaitAsync(TestContext.Current.CancellationToken);
                for (int i = 0; i < 100 && supervisor.State.Status != RunnerStatus.NeedsRegistration; i++) await Task.Delay(10, TestContext.Current.CancellationToken);
                Assert.Equal(RunnerStatus.NeedsRegistration, supervisor.State.Status);
            }
            finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
        }
    private static T Fake<T>() where T : class => DispatchProxy.Create<T, EmptyProxy>();

    public class EmptyProxy : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => throw new NotSupportedException();
    }

    private sealed class Processes(Child? process = null) : IProcessRunner
    {
        public ProcessSpec? Spec { get; private set; }
        public Child Process { get; } = process ?? new(7, ["Runner started"]);
        public Task<ProcessResult> RunAsync(ProcessSpec spec, TimeSpan timeout, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IManagedProcess Start(ProcessSpec spec) { Spec = spec; return Process; }
        public int StartDetached(ProcessSpec spec) => throw new NotSupportedException();
    }

    private sealed class Child(int code, string[] lines, Action<string>? observe = null) : IManagedProcess
    {
        private readonly TaskCompletionSource<int> exit = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Id => Environment.ProcessId;
        public Task<int> Completion => exit.Task;
        public async IAsyncEnumerable<ProcessOutputLine> ReadOutputAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            foreach (string line in lines) { observe?.Invoke(line); yield return new(line, line.Contains("no longer exists", StringComparison.Ordinal)); }
            exit.TrySetResult(code);
            await Task.CompletedTask;
        }
        public bool Interrupt() => true;
        public void KillTree() { }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
