using System.Reflection;
using BuildPane.Core.Abstractions;
using BuildPane.Core.Configuration;
using BuildPane.Core.History;
using BuildPane.Core.Logging;
using BuildPane.Core.Models;
using BuildPane.Core.Redaction;
using BuildPane.Runner.Supervision;

namespace BuildPane.Tests.Runner;

public sealed class LocalDashboardSourceTests
{
    [Fact]
    public async Task Restart_command_requires_an_id_and_shutdown_completes_source()
    {
        string root = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        try
        {
            var paths = new AppPaths(root);
            var fleet = new Fleet();
            var redactor = new SecretRedactor();
            await using var source = new LocalDashboardSource(fleet, Fake<IHostMetricsProvider>(), new SqliteRunHistoryStore(paths), new LogHub(redactor, TimeProvider.System), new(), "1", TimeProvider.System);
            Assert.False((await source.SendAsync(new(DashboardCommandKind.RestartRunner), TestContext.Current.CancellationToken)).Accepted);
            Assert.True((await source.SendAsync(new(DashboardCommandKind.Shutdown), TestContext.Current.CancellationToken)).Accepted);
            Assert.Null(await source.Completion.WaitAsync(TestContext.Current.CancellationToken));
            Assert.True(fleet.Stopped);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    private static T Fake<T>() where T : class => DispatchProxy.Create<T, EmptyProxy>();
    public class EmptyProxy : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => throw new NotSupportedException();
    }

    private sealed class Fleet : IRunnerFleet
    {
        public bool Stopped { get; private set; }
        public IReadOnlyList<RunnerState> States => [];
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StopAsync(StopMode mode, CancellationToken cancellationToken = default) { Stopped = true; return Task.CompletedTask; }
        public Task<bool> RestartAsync(string runnerId, CancellationToken cancellationToken = default) => Task.FromResult(false);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
