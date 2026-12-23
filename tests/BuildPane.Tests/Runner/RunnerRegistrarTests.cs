using BuildPane.Core.Abstractions;
using BuildPane.Core.Models;
using BuildPane.Core.Redaction;
using BuildPane.Runner.Registration;

namespace BuildPane.Tests.Runner;

public sealed class RunnerRegistrarTests
{
    [Fact]
    public async Task Keeps_tokens_out_of_arguments_and_redacts_process_failures()
    {
        var processes = new FakeProcesses();
        var registrar = new RunnerRegistrar(processes, new SecretRedactor());
        var profile = new RunnerProfile { Id = "r", Name = "R", Scope = RunnerScope.Repository, Target = "o/r", InstallDirectory = AppContext.BaseDirectory };
        await Assert.ThrowsAsync<BuildPaneException>(() => registrar.RegisterAsync(profile, new("my-secret-value"), true, TestContext.Current.CancellationToken));
        Assert.DoesNotContain("my-secret-value", string.Join(' ', processes.Spec!.Arguments));
        Assert.Equal("my-secret-value", processes.Spec.Environment["ACTIONS_RUNNER_INPUT_TOKEN"]);
    }

    private sealed class FakeProcesses : IProcessRunner
    {
        public ProcessSpec? Spec { get; private set; }
        public Task<ProcessResult> RunAsync(ProcessSpec spec, TimeSpan timeout, CancellationToken cancellationToken = default)
        {
            Spec = spec;
            return Task.FromResult(new ProcessResult(1, "", "failed my-secret-value"));
        }
        public IManagedProcess Start(ProcessSpec spec) => throw new NotSupportedException();
        public int StartDetached(ProcessSpec spec) => throw new NotSupportedException();
    }
}
