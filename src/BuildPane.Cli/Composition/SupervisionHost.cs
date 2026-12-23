using BuildPane.Core.Abstractions;
using BuildPane.Core.Models;
using BuildPane.Runner.Supervision;

namespace BuildPane.Cli.Composition;

public sealed class SupervisionHost(ISupervisorLock supervisorLock, IRunnerFleet fleet, LocalDashboardSource source, ShutdownSignals? signals = null)
{
    public async Task RunAsync(Func<IDashboardSource, CancellationToken, Task> callback, CancellationToken cancellationToken)
    {
        using IDisposable lease = supervisorLock.TryAcquire() ?? throw new BuildPaneException("Another BuildPane process is supervising this home; the daemon is not reachable.");
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Task? forced = null;
        using var force = signals?.Token.Register(() => { forced = fleet.StopAsync(StopMode.CancelJobs, CancellationToken.None); });
        try
        {
            await fleet.StartAsync(lifetime.Token);
            await source.StartAsync(lifetime.Token);
            await callback(source, lifetime.Token);
        }
        finally
        {
            await lifetime.CancelAsync();
            await fleet.StopAsync(signals?.Token.IsCancellationRequested == true ? StopMode.CancelJobs : StopMode.Drain, CancellationToken.None);
            if (forced is not null) await forced;
            await source.DisposeAsync();
            await fleet.DisposeAsync();
        }
    }
}
