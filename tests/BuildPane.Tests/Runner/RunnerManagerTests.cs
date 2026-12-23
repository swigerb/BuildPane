using System.Reflection;
using BuildPane.Core.Abstractions;
using BuildPane.Core.Configuration;
using BuildPane.Core.Models;
using BuildPane.Runner.Provisioning;

namespace BuildPane.Tests.Runner;

public sealed class RunnerManagerTests
{
    [Fact]
    public async Task Rejects_duplicate_names_before_downloading()
    {
        string root = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        try
        {
            var paths = new AppPaths(root);
            var config = new JsonConfigStore(paths);
            var profile = new RunnerProfile { Id = "r", Name = "R", Scope = RunnerScope.Repository, Target = "o/r", InstallDirectory = Path.Combine(root, "r") };
            await config.UpdateAsync(value => value with { Runners = [profile] }, TestContext.Current.CancellationToken);
            var manager = new RunnerManager(config, Fake<IRunnerDownloader>(), Fake<IRunnerRegistrar>(), Fake<IGitHubClient>(), Fake<IHookManager>(), Fake<ISupervisorLock>(), paths);
            await Assert.ThrowsAsync<BuildPaneException>(() => manager.AddAsync(new() { Name = "R", Scope = RunnerScope.Repository, Target = "o/r" }, cancellationToken: TestContext.Current.CancellationToken));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    private static T Fake<T>() where T : class => DispatchProxy.Create<T, EmptyProxy>();
    public class EmptyProxy : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => throw new NotSupportedException();
    }
}
