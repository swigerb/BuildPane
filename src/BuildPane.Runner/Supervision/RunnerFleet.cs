using BuildPane.Core.Abstractions;
using BuildPane.Core.Models;
using BuildPane.Runner.Provisioning;

namespace BuildPane.Runner.Supervision;

public sealed class RunnerFleet(IConfigStore config, SupervisorServices services, IHookManager? hooks = null, IPowerReader? power = null) : IRunnerFleet
{
    private sealed class Member(RunnerSupervisor supervisor, RunnerProfile profile)
    {
        internal RunnerSupervisor Supervisor { get; } = supervisor;

        /// <summary>As configured when supervision of this runner began.</summary>
        internal RunnerProfile Profile { get; } = profile;

        /// <summary>Set once the runner is no longer wanted; completes when it has stopped and left the fleet.</summary>
        internal Task? Leaving { get; set; }
        internal StopMode LeavingMode { get; set; }
    }

    private List<Member> members = [];
    // Folders whose registration was used up but kept for a removal. If that is called off, the runner must register again.
    private List<string> usedRegistrations = [];
    private readonly object gate = new();
    // Covers reading or saving the configuration together with applying it, so an older read can't undo a newer command.
    private readonly SemaphoreSlim applyGate = new(1, 1);
    private CancellationTokenSource? watcherCancellation;
    private Task? watcher;
    private bool stopped;
    private int disposed;
    private static readonly TimeSpan PowerInterval = TimeSpan.FromSeconds(10);
    private BuildPaneSettings settings = new();
    private RunnerHold? hold;
    private PowerState? powerState;
    private long? powerRead;
    private long zoneRead;

    public RunnerHold? Hold => Volatile.Read(ref hold);

    public IReadOnlyList<RunnerState> States { get { lock (gate) return members.Select(member => member.Supervisor.State).ToArray(); } }

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        await applyGate.WaitAsync(cancellationToken);
        try
        {
            BuildPaneConfig configuration = await config.LoadAsync(cancellationToken);
            foreach (RunnerProfile profile in configuration.Runners.Where(profile => profile.Removing is not null))
                services.Log.Publish(profile.Id, LogSource.BuildPane, LogSeverity.Warning, $"Not started because its removal has not finished. Run 'buildpane runner remove {profile.Id}' to finish it.");
            settings = configuration.Settings;
            // Before anything starts, so that no runner takes a job for a moment.
            await UpdateHoldAsync(cancellationToken);
            await ApplyAsync(configuration, cancellationToken);
            lock (gate)
            {
                if (watcher is not null || stopped) return;
                watcherCancellation = new();
                watcher = WatchConfigAsync(watcherCancellation.Token);
            }
        }
        finally { applyGate.Release(); }
    }

    public async Task StopAsync(StopMode mode, CancellationToken cancellationToken = default)
    {
        Task? pending;
        lock (gate) { stopped = true; watcherCancellation?.Cancel(); pending = watcher; }
        if (pending is not null) await pending;
        IRunnerSupervisor[] current;
        lock (gate) current = members.Select(member => member.Supervisor).ToArray();
        await Task.WhenAll(current.Select(runner => runner.StopAsync(mode, cancellationToken)));
    }

    public async Task<bool> RestartAsync(string runnerId, CancellationToken cancellationToken = default)
    {
        RunnerSupervisor? runner = Find(runnerId)?.Supervisor;
        if (runner is null) return false;
        await runner.RestartAsync(cancellationToken);
        return true;
    }

    public async Task<DashboardCommandResult> CancelJobAsync(string runnerId, Guid? jobId = null, CancellationToken cancellationToken = default)
    {
        // Also while the runner is leaving: its job still runs, and canceling it lets the runner go sooner.
        RunnerSupervisor? runner = Find(runnerId)?.Supervisor;
        return runner is null ? new(false, "Unknown runner.") : await runner.CancelJobAsync(jobId, cancellationToken);
    }

    public async Task<bool> SetPausedAsync(string runnerId, bool paused, CancellationToken cancellationToken = default)
    {
        await applyGate.WaitAsync(cancellationToken);
        try
        {
            BuildPaneConfig updated = await config.UpdateAsync(value => value.Runners.Any(runner => runner.Id == runnerId)
                ? value with { Runners = value.Runners.Select(runner => runner.Id == runnerId ? runner with { Paused = paused } : runner).ToArray() } : value, cancellationToken);
            if (!updated.Runners.Any(runner => runner.Id == runnerId)) return false;
            Task change = Task.CompletedTask;
            lock (gate)
            {
                // Resuming a runner that is on its way out would start it again, and so would resuming one during a shutdown.
                // That does not wait, and a stop must not slip in between.
                if (Find(runnerId) is { Leaving: null } member && (paused || !stopped)) change = member.Supervisor.SetPausedAsync(paused, cancellationToken);
            }
            await change;
            return true;
        }
        finally { applyGate.Release(); }
    }

    public async Task<bool> RunWhileIdleAsync(string runnerId, RunnerHold reason, Func<Task> action, CancellationToken cancellationToken = default)
    {
        RunnerSupervisor supervisor;
        Task<bool> begin;
        lock (gate)
        {
            if (stopped || Find(runnerId) is not { Leaving: null } member) return false;
            supervisor = member.Supervisor;
            begin = supervisor.BeginMaintenanceAsync(reason, cancellationToken);
        }
        try
        {
            if (!await begin) return false;
            await action();
            return true;
        }
        finally
        {
            Task end = Task.CompletedTask;
            // Coming back during a shutdown or a removal would start it again.
            lock (gate) if (!stopped && Find(runnerId) is { Leaving: null } member && member.Supervisor == supervisor) end = supervisor.EndMaintenanceAsync();
            await end;
        }
    }

    private Member? Find(string runnerId)
    {
        lock (gate) return members.FirstOrDefault(member => member.Profile.Id == runnerId);
    }

    private async Task WatchConfigAsync(CancellationToken token)
    {
        using PeriodicTimer timer = new(TimeSpan.FromSeconds(1), services.Time);
        string? reported = null;
        try
        {
            while (await timer.WaitForNextTickAsync(token))
            {
                await applyGate.WaitAsync(token);
                try
                {
                    BuildPaneConfig changed = await ReadChangesAsync(token);
                    settings = changed.Settings;
                    await ApplyAsync(changed, token);
                    if (reported is not null) services.Log.Publish(null, LogSource.BuildPane, LogSeverity.Info, "The configuration can be read again.");
                    reported = null;
                }
                catch (Exception error) when (error is not OutOfMemoryException && !(error is OperationCanceledException && token.IsCancellationRequested))
                {
                    if (reported != error.Message)
                        services.Log.Publish(null, LogSource.BuildPane, LogSeverity.Error, "Could not apply configuration changes; the current runners keep running: " + services.Redactor.Redact(error.Message));
                    reported = error.Message;
                }
                finally
                {
                    // Also with the last known settings while the file is unusable.
                    try { await UpdateHoldAsync(token); }
                    catch (Exception error) when (error is not OutOfMemoryException && !(error is OperationCanceledException && token.IsCancellationRequested))
                    { services.Log.Publish(null, LogSource.BuildPane, LogSeverity.Error, "Could not check quiet hours and power: " + services.Redactor.Redact(error.Message)); }
                    finally { applyGate.Release(); }
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private async Task UpdateHoldAsync(CancellationToken token)
    {
        // A laptop can travel to another time zone.
        if (settings.QuietHours.Count > 0 && services.Time.GetElapsedTime(zoneRead) >= TimeSpan.FromMinutes(1)) { TimeZoneInfo.ClearCachedData(); zoneRead = services.Time.GetTimestamp(); }
        if (power is null || !settings.Battery.Pause && settings.Battery.PauseBelowPercent == 0) (powerState, powerRead) = (null, null);
        else if (powerRead is not { } read || services.Time.GetElapsedTime(read) >= PowerInterval)
        {
            powerState = await power.ReadAsync(token);
            powerRead = services.Time.GetTimestamp();
        }
        RunnerHold? next = RunnerRules.Hold(settings, services.Time.GetUtcNow(), services.Time.LocalTimeZone, powerState);
        if (next == hold) return;
        if (next is null || hold is null || next.Until != hold.Until) services.Log.Publish(null, LogSource.BuildPane, LogSeverity.Info, next is null ? "Runners take jobs again." : next.Text + " Runners finish their job and take no new ones.");
        Task[] changes;
        lock (gate)
        {
            Volatile.Write(ref hold, next);
            // Coming back during a shutdown would start them again.
            changes = stopped ? [] : [.. members.Where(member => member.Leaving is null).Select(member => member.Supervisor.SetHoldAsync(next, token))];
        }
        await Task.WhenAll(changes);
    }

    /// <summary>A missing file reads as an empty configuration, which must not stop every runner.</summary>
    private async Task<BuildPaneConfig> ReadChangesAsync(CancellationToken token)
    {
        BuildPaneConfig current = await config.LoadAsync(token);
        if (current.Runners.Count > 0) return current;
        lock (gate) if (members.Count == 0) return current;
        if (!File.Exists(services.Paths.ConfigFile)) throw new BuildPaneException($"{services.Paths.ConfigFile} is missing.");
        // An editor may have been replacing the file during the first read.
        return await config.LoadAsync(token);
    }

    /// <summary>Makes the fleet match the configuration. Never waits for a job.</summary>
    private async Task ApplyAsync(BuildPaneConfig current, CancellationToken token)
    {
        Member[] present;
        lock (gate) present = members.ToArray();
        foreach (Member member in present)
        {
            RunnerProfile? profile = current.Runners.FirstOrDefault(value => value.Id == member.Profile.Id);
            if (profile is null || !Wanted(profile) || !SameRunner(profile, member.Profile))
            {
                member.Supervisor.BeingRemoved = profile?.Removing is not null;
                Leave(member, profile?.Removing ?? StopMode.Drain);
            }
            else if (member.Leaving is null)
            {
                if (profile.Paused != member.Supervisor.Profile.Paused) await member.Supervisor.SetPausedAsync(profile.Paused, token);
                lock (gate) if (!stopped) member.Supervisor.RetryAfterLock();
            }
        }
        // A completed removal has unregistered the runner, and a new one in the same folder has its own registration.
        lock (gate) usedRegistrations = [.. usedRegistrations.Where(folder => current.Runners.Any(profile => RunnerPaths.Same(profile.InstallDirectory, folder)))];
        foreach (RunnerProfile profile in current.Runners)
        {
            // A runner that is wanted again while it is leaving is added once it has left.
            if (!Wanted(profile) || Find(profile.Id) is not null || LeavingFrom(profile.InstallDirectory)) continue;
            token.ThrowIfCancellationRequested();
            if (hooks is not null)
            {
                try { await hooks.RefreshAsync(profile, token); }
                catch (OperationCanceledException) { throw; }
                catch (Exception error) when (error is not OutOfMemoryException)
                { services.Log.Publish(profile.Id, LogSource.BuildPane, LogSeverity.Warning, "Could not refresh job hooks; starting with existing scripts: " + services.Redactor.Redact(error.Message)); }
            }
            lock (gate)
            {
                if (stopped) return;
                bool used = usedRegistrations.RemoveAll(folder => RunnerPaths.Same(profile.InstallDirectory, folder)) > 0;
                var added = new Member(new RunnerSupervisor(profile, current.Settings.MinuteMultipliers, services, current.Settings.MinutePrices) { UsedRegistration = used, Hold = hold }, profile);
                members = [.. members.Append(added).OrderBy(member => Position(current, member.Profile.Id))];
                // Starting does not wait, and a stop must not slip in between.
                _ = added.Supervisor.StartAsync(CancellationToken.None);
            }
        }
    }

    /// <summary>Whether a runner that is still stopping uses this folder, for example under its previous id.</summary>
    private bool LeavingFrom(string directory)
    {
        lock (gate) return members.Any(member => member.Leaving is not null && RunnerPaths.Same(member.Profile.InstallDirectory, directory));
    }

    private static bool Wanted(RunnerProfile profile) => profile.Enabled && profile.Removing is null;

    /// <summary>False when the id now stands for a runner with other settings, which needs a new supervisor.</summary>
    private static bool SameRunner(RunnerProfile first, RunnerProfile second) =>
        first.Labels.SequenceEqual(second.Labels, StringComparer.Ordinal) &&
        first with { Labels = second.Labels, Paused = second.Paused, Enabled = second.Enabled, Removing = second.Removing } == second;

    private static int Position(BuildPaneConfig current, string id)
    {
        for (int index = 0; index < current.Runners.Count; index++) if (current.Runners[index].Id == id) return index;
        return int.MaxValue;
    }

    private void Leave(Member member, StopMode mode)
    {
        lock (gate)
        {
            if (member.Leaving is null)
            {
                member.LeavingMode = mode;
                member.Leaving = LeaveAsync(member, mode);
            }
            else if (mode == StopMode.CancelJobs && member.LeavingMode == StopMode.Drain)
            {
                member.LeavingMode = mode;
                // LeaveAsync observes the outcome, because both calls wait for the same exit.
                _ = member.Supervisor.StopAsync(mode, finishRegistration: true);
            }
        }
    }

    private async Task LeaveAsync(Member member, StopMode mode)
    {
        await Task.Yield();
        try
        {
            await member.Supervisor.StopAsync(mode, finishRegistration: true);
            await member.Supervisor.DisposeAsync();
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            services.Log.Publish(member.Profile.Id, LogSource.BuildPane, LogSeverity.Error, "Could not stop the runner cleanly: " + services.Redactor.Redact(error.Message));
        }
        lock (gate)
        {
            if (member.Supervisor.UsedRegistration) usedRegistrations.Add(member.Profile.InstallDirectory);
            members = [.. members.Where(value => value != member)];
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        Task? pending;
        lock (gate) { stopped = true; watcherCancellation?.Cancel(); pending = watcher; }
        if (pending is not null) await pending;
        watcherCancellation?.Dispose();
        Member[] current;
        lock (gate) current = members.ToArray();
        foreach (Member member in current)
        {
            await member.Supervisor.DisposeAsync();
            if (member.Leaving is not null) await member.Leaving;
        }
    }
}
