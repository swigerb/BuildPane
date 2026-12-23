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

    private static T Fake<T>() where T : class => DispatchProxy.Create<T, EmptyProxy>();

    public class EmptyProxy : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => throw new NotSupportedException();
    }

    private sealed class Processes : IProcessRunner
    {
        public ProcessSpec? Spec { get; private set; }
        public Child Process { get; } = new();
        public Task<ProcessResult> RunAsync(ProcessSpec spec, TimeSpan timeout, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IManagedProcess Start(ProcessSpec spec) { Spec = spec; return Process; }
        public int StartDetached(ProcessSpec spec) => throw new NotSupportedException();
    }

    private sealed class Child : IManagedProcess
    {
        private readonly TaskCompletionSource<int> exit = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Id => Environment.ProcessId;
        public Task<int> Completion => exit.Task;
        public async IAsyncEnumerable<ProcessOutputLine> ReadOutputAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            yield return new("Runner started", false);
            exit.TrySetResult(7);
            await Task.CompletedTask;
        }
        public bool Interrupt() => true;
        public void KillTree() { }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
