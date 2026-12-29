using BuildPane.Core.Abstractions;
using BuildPane.Core.Models;

namespace BuildPane.Runner.Supervision;

public sealed class RunnerSupervisor(RunnerProfile profile, MinuteMultipliers multipliers, SupervisorServices services, MinutePrices? prices = null) : IRunnerSupervisor
{
    // Longer than for a stop: a killed listener leaves its session open on GitHub, which can block the next start.
    private static readonly TimeSpan CancelTimeout = TimeSpan.FromSeconds(60);
    private readonly object gate = new();
    private RunnerState state = new() { RunnerId = profile.Id, Name = profile.Name, Target = profile.Target, Status = profile.Paused ? RunnerStatus.Paused : RunnerStatus.Stopped, ChangedAt = services.Time.GetUtcNow(), Labels = profile.Labels, Ephemeral = profile.Ephemeral };
    private Task? loop;
    private CancellationTokenSource? lifetime;
    private IDisposable? lease;
    private IManagedProcess? process;
    private bool stopping;
    // Stopping without waiting for the job, which then ends as canceled, whatever the listener still says about it.
    private bool jobStopped;
    // By the user or by a rule.
    private bool paused = profile.Paused;
    private bool userPaused = profile.Paused;
    private RunnerHold? hold;
    // While its folder is being cleaned.
    private RunnerHold? maintenance;
    private bool registering;
    private bool lockHeld;
    private bool beingRemoved;
    private bool usedRegistration;
    private bool restart;
    private bool jobFinished;
    // The job being canceled; kept until the interrupted listener has exited.
    private Guid? cancelingJob;
    private bool registrationLost;
    private int failures;
    private DateTimeOffset? healthy;
    private CancellationTokenSource? jobCancellation;
    private Task? diagnostics;
    private Task? hookEvents;
    private Task lastSave = Task.CompletedTask;
    private readonly Dictionary<Guid, JobLogCapture> visibilityJobs = [];
    private JobResult? workerResult;
    private JobLogCapture? capture;
    private readonly List<Task> lateSaves = [];

    public RunnerProfile Profile { get { lock (gate) return profile with { Paused = userPaused }; } }
    public RunnerState State { get { lock (gate) return state; } }

    /// <summary>
    /// Whether the runner is stopping for <c>runner remove</c>, which unregisters it on GitHub and needs its registration for that.
    /// </summary>
    internal bool BeingRemoved { set { lock (gate) beingRemoved = value; } }

    /// <summary>The rule in force when this runner is added.</summary>
    internal RunnerHold? Hold { init { hold = value; paused |= value is not null; } }

    /// <summary>
    /// Whether an ephemeral runner may still have the registration that its last job used up. It is removed before the next start.
    /// </summary>
    internal bool UsedRegistration { get { lock (gate) return usedRegistration; } init => usedRegistration = value; }

    /// <summary>Starts again if the last start failed only because something else held the runner's lock.</summary>
    internal void RetryAfterLock()
    {
        lock (gate)
        {
            if (lockHeld && !stopping && !paused) _ = StartAsync(CancellationToken.None);
        }
    }

    public Task StartAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (gate)
        {
            if (paused) { Set(RunnerStatus.Paused); return Task.CompletedTask; }
            if (loop is not null && !loop.IsCompleted) return Task.CompletedTask;
            bool acquireAfterCleaning;
            try
            {
                using IDisposable? cleaning = services.Lock.TryAcquireCleaning(profile);
                acquireAfterCleaning = cleaning is null;
                if (!acquireAfterCleaning)
                {
                    lease = services.Lock.TryAcquireRunner(profile);
                    if (lease is null) { LockUnavailable(); return Task.CompletedTask; }
                }
            }
            catch (BuildPaneException error) { Set(RunnerStatus.Faulted, services.Redactor.Redact(error.Message)); return Task.CompletedTask; }
            stopping = false;
            jobStopped = false;
            restart = false;
            lockHeld = false;
            jobFinished = false;
            registrationLost = false;
            failures = 0;
            lifetime = new();
            var token = lifetime.Token;
            if (acquireAfterCleaning) Set(RunnerStatus.Starting);
            loop = Task.Run(() => RunAsync(token, acquireAfterCleaning), CancellationToken.None);
        }
        return Task.CompletedTask;
    }

    private void LockUnavailable()
    {
        // A retry that fails again is not news.
        if (!lockHeld || state.Status != RunnerStatus.Faulted) Set(RunnerStatus.Faulted, "Another process is supervising this runner.");
        lockHeld = true;
    }

    public Task StopAsync(StopMode mode, CancellationToken cancellationToken = default) => StopAsync(mode, false, cancellationToken);

    /// <param name="finishRegistration">
    /// Let a registration that has begun finish even when canceling jobs, so that the runner can be unregistered. An
    /// interrupted one can exist on GitHub without a trace on this machine. Draining always does this.
    /// </param>
    internal async Task StopAsync(StopMode mode, bool finishRegistration, CancellationToken cancellationToken = default)
    {
        lock (gate)
        {
            stopping = true;
            restart = false;
            if (state.Status is RunnerStatus.Stopped or RunnerStatus.Paused && (loop is null || loop.IsCompleted)) return;
            jobStopped |= mode == StopMode.CancelJobs && state.CurrentJob is { CompletedAt: null };
            if (state.CurrentJob is not null && state.CurrentJob.CompletedAt is null && mode == StopMode.Drain) { Set(cancelingJob is null ? RunnerStatus.Draining : RunnerStatus.Stopping); }
            else if (state.Status == RunnerStatus.Draining && mode == StopMode.CancelJobs) { Set(RunnerStatus.Stopping); Interrupt(); }
            else if (process is not null) { Set(RunnerStatus.Stopping); Interrupt(); }
            else if (!registering || mode == StopMode.CancelJobs && !finishRegistration) lifetime?.Cancel();
            if (state.Status is RunnerStatus.Faulted or RunnerStatus.NeedsRegistration)
            {
                Set(paused ? RunnerStatus.Paused : RunnerStatus.Stopped);
            }
        }
        Task? running;
        lock (gate) running = loop;
        if (running is not null) await running.WaitAsync(cancellationToken);
    }

    public async Task RestartAsync(CancellationToken cancellationToken = default)
    {
        Task start;
        lock (gate)
        {
            // A canceled job already ends in a restart.
            if (stopping || paused || cancelingJob is not null) return;
            if (state.Status is RunnerStatus.Faulted or RunnerStatus.NeedsRegistration or RunnerStatus.BackingOff or RunnerStatus.Updating)
            {
                if (loop is not null && !loop.IsCompleted) { restart = true; lifetime?.Cancel(); return; }
            }
            if (state.CurrentJob is not null && state.CurrentJob.CompletedAt is null)
            {
                restart = true;
                Set(RunnerStatus.Draining);
                return;
            }
            if (loop is not null && !loop.IsCompleted) { restart = true; Interrupt(); return; }
            restart = false;
            // Starting clears a stop request, so none may arrive in between.
            start = StartAsync(cancellationToken);
        }
        await start;
    }

    public Task<DashboardCommandResult> CancelJobAsync(Guid? jobId = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string name;
        lock (gate)
        {
            if (state.CurrentJob is not { CompletedAt: null } job || process is null)
                return Task.FromResult(new DashboardCommandResult(false, jobId is null ? "The runner has no active job." : "That job has already finished."));
            if (jobId is not null && job.Id != jobId) return Task.FromResult(new DashboardCommandResult(false, "That job has already finished; the runner is on another one."));
            if (cancelingJob is not null) return Task.FromResult(new DashboardCommandResult(true, "The job is already being canceled."));
            cancelingJob = job.Id;
            name = job.JobName;
            Set(RunnerStatus.Stopping, "Canceling the active job.");
            Interrupt(CancelTimeout);
        }
        services.Log.Publish(profile.Id, LogSource.BuildPane, LogSeverity.Warning, "Canceling job on request: " + name);
        return Task.FromResult(new DashboardCommandResult(true));
    }

    public Task SetPausedAsync(bool paused, CancellationToken cancellationToken = default) => ChangePauseAsync(() => userPaused = paused, cancellationToken);

    /// <summary>Like a pause, but by a rule. The runner comes back when neither the rule nor the user pauses it.</summary>
    internal Task SetHoldAsync(RunnerHold? hold, CancellationToken cancellationToken = default) => ChangePauseAsync(() => this.hold = hold, cancellationToken);

    /// <summary>Stops an idle runner until <see cref="EndMaintenanceAsync"/>. False when it isn't idle or doesn't stop.</summary>
    internal async Task<bool> BeginMaintenanceAsync(RunnerHold reason, CancellationToken cancellationToken)
    {
        Task change, running;
        lock (gate)
        {
            if (stopping || maintenance is not null || state.CurrentJob is { CompletedAt: null } || state.Status is not (RunnerStatus.Listening or RunnerStatus.Paused)) return false;
            change = ChangePauseAsync(() => maintenance = reason, cancellationToken);
            running = loop ?? Task.CompletedTask;
        }
        await change;
        try { await running.WaitAsync(TimeSpan.FromMinutes(1), services.Time, cancellationToken); }
        catch (TimeoutException) { return false; }
        lock (gate) return state.Status == RunnerStatus.Paused;
    }

    internal Task EndMaintenanceAsync()
    {
        lock (gate) return maintenance is null ? Task.CompletedTask : ChangePauseAsync(() => maintenance = null, CancellationToken.None);
    }

    private async Task ChangePauseAsync(Action change, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        bool start = false;
        lock (gate)
        {
            change();
            bool paused = userPaused || hold is not null || maintenance is not null;
            state = WithHold(state);
            if (this.paused == paused)
            {
                // Repeating resume retries a start that failed, but leaves a working runner alone.
                if (paused || stopping) return;
                if (loop is not null && !loop.IsCompleted)
                {
                    if (state.Status == RunnerStatus.Faulted) restart = true;
                    return;
                }
            }
            this.paused = paused;
            if (paused)
            {
                restart = false;
                if (state.CurrentJob is { CompletedAt: null }) Set(cancelingJob is null ? RunnerStatus.Draining : RunnerStatus.Stopping);
                else if (process is not null) { Set(RunnerStatus.Stopping); Interrupt(); }
                else if (loop is not null && !loop.IsCompleted)
                {
                    Set(RunnerStatus.Stopping);
                    if (!registering) lifetime?.Cancel();
                }
                else Set(RunnerStatus.Paused);
            }
            else if (state.CurrentJob is { CompletedAt: null })
            {
                Set(cancelingJob is null ? RunnerStatus.Busy : RunnerStatus.Stopping);
            }
            else if (loop is not null && !loop.IsCompleted)
            {
                restart = true;
                if (process is not null) Interrupt();
                else if (!registering) lifetime?.Cancel();
            }
            else start = true;
        }
        if (start) await StartAsync(cancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync(StopMode.CancelJobs);
        lease?.Dispose();
        lifetime?.Dispose();
    }

    private async Task RunAsync(CancellationToken cancellationToken, bool acquireAfterCleaning = false)
    {
        try
        {
            if (acquireAfterCleaning)
            {
                await WaitForCleaningAsync(cancellationToken);
                lock (gate)
                {
                    if (stopping || paused) return;
                    lease = services.Lock.TryAcquireRunner(profile);
                    if (lease is null) { LockUnavailable(); return; }
                }
            }
            while (true)
            {
                lock (gate) if (stopping || paused) break;
                await WaitForCleaningAsync(cancellationToken);
                if (usedRegistration) await RemoveUsedRegistrationAsync();
                if (profile.Ephemeral && (jobFinished || !services.Registrar.IsRegistered(profile)))
                {
                    Set(RunnerStatus.Recycling);
                    try
                    {
                        SecretValue token = await services.GitHub.CreateRunnerTokenAsync(RunnerTokenKind.Registration, profile.Scope, profile.Target, profile.GitHubUrl, cancellationToken);
                        lock (gate) { if (stopping || paused) break; registering = true; }
                        try { await services.Registrar.RegisterAsync(profile, token, true, cancellationToken); }
                        finally { lock (gate) registering = false; }
                    }
                    catch (RegistrationTokenRequiredException exception) { Set(RunnerStatus.NeedsRegistration, services.Redactor.Redact(exception.Message)); break; }
                    jobFinished = false;
                }
                lock (gate)
                {
                    if (stopping || paused) break;
                    Set(RunnerStatus.Starting);
                }
                var environment = new Dictionary<string, string?>(StringComparer.Ordinal) { ["ACTIONS_RUNNER_RETURN_VERSION_DEPRECATED_EXIT_CODE"] = "1", ["GH_TOKEN"] = null, ["GITHUB_TOKEN"] = null, ["GH_CONFIG_DIR"] = null, ["BUILDPANE_SERVICE"] = null };
                foreach (string key in Environment.GetEnvironmentVariables().Keys.Cast<string>().Where(key => key.StartsWith("ACTIONS_RUNNER_INPUT_", StringComparison.OrdinalIgnoreCase))) environment[key] = null;
                bool windows = OperatingSystem.IsWindows();
                string executable = Path.Combine(profile.InstallDirectory, "bin", windows ? "Runner.Listener.exe" : "Runner.Listener");
                IManagedProcess? child;
                IDisposable? cleaning;
                lock (gate)
                {
                    if (stopping || paused) break;
                    cancellationToken.ThrowIfCancellationRequested();
                    cleaning = services.Lock.TryAcquireCleaning(profile);
                    if (cleaning is null) { child = null; }
                    else
                    {
                        try
                        {
                            child = services.Processes.Start(new(executable, ["run"]) { WorkingDirectory = profile.InstallDirectory, Environment = environment });
                            process = child; registrationLost = false; state = state with { ProcessId = child.Id, StartedAt = services.Time.GetUtcNow() };
                        }
                        finally { cleaning.Dispose(); }
                    }
                }
                if (cleaning is null) { await WaitForCleaningAsync(cancellationToken); continue; }
                if (child is null) continue;
                DateTimeOffset start = services.Time.GetUtcNow();
                using var outputCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                Task output = ConsumeAsync(child, outputCancellation.Token);
                int code;
                try { code = await child.Completion; }
                finally
                {
                    await output;
                    if (diagnostics is not null && state.CurrentJob is not null) await Task.Delay(TimeSpan.FromMilliseconds(300), services.Time, CancellationToken.None);
                    lock (gate) process = null;
                    await child.DisposeAsync();
                }
                bool canceled;
                lock (gate)
                {
                    if (state.CurrentJob is { CompletedAt: null } open) Complete(open, (cancelingJob is not null || jobStopped && workerResult is null) && workerResult is not (JobResult.Succeeded or JobResult.SucceededWithIssues) ? JobResult.Canceled : workerResult ?? JobResult.Unknown, services.Time.GetUtcNow());
                    canceled = cancelingJob is not null;
                    cancelingJob = null;
                    // Keeps a pause or resume from canceling the loop while the registration is being removed.
                    usedRegistration = profile.Ephemeral && jobFinished;
                    registering = usedRegistration && !beingRemoved;
                }
                if (registering) await RemoveUsedRegistrationAsync();
                lock (gate)
                {
                    registering = false;
                    if (stopping) break;
                    if (paused) break;
                    // The interrupt ended the listener as well, so start it again unless its exit needs other handling.
                    if (restart || canceled && !registrationLost && code is not (3 or 4)) { restart = false; continue; }
                }
                if (registrationLost) { Set(RunnerStatus.NeedsRegistration); break; }
                if (code == 0 && profile.Ephemeral && jobFinished) continue;
                if (code == 0 && profile.Ephemeral && !jobFinished) { Set(RunnerStatus.Stopped); break; }
                if (code is 3 or 4) { Set(RunnerStatus.Updating); await UpdateAsync(cancellationToken); continue; }
                if (code == 1 && state.Status == RunnerStatus.NeedsRegistration) { Set(RunnerStatus.NeedsRegistration); break; }
                if (code is 1 or 5 or 7) { Set(RunnerStatus.Faulted, code == 7 ? "Runner version is too old; run buildpane runner update." : $"Runner exited with code {code}."); break; }
                if ((code == 0 && !profile.Ephemeral) || code is 2 or 6 || code > 7 || code < 0)
                {
                    if (services.Time.GetUtcNow() - start >= TimeSpan.FromMinutes(5)) failures = 0;
                    int exponent = Math.Min(failures++, 8);
                    double delay = Math.Min(300, Math.Pow(2, exponent));
                    if (failures > 1) delay = Math.Min(300, delay + delay * (Random.Shared.NextDouble() * 0.2 - 0.1));
                    DateTimeOffset retry = services.Time.GetUtcNow().AddSeconds(delay);
                    Set(RunnerStatus.BackingOff, code == 6 ? "Runner configuration changed; restarting." : "Runner exited; retrying.", retry);
                    await Task.Delay(TimeSpan.FromSeconds(delay), services.Time, cancellationToken);
                }
                else if (code == 0) { Set(RunnerStatus.Stopped); break; }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception exception) when (exception is not OutOfMemoryException) { Set(RunnerStatus.Faulted, services.Redactor.Redact(exception.Message)); }
        finally
        {
            if (jobCancellation is not null) await jobCancellation.CancelAsync();
            if (diagnostics is not null) { try { await diagnostics; } catch (Exception e) when (e is not OutOfMemoryException) { services.Log.Publish(profile.Id, LogSource.BuildPane, LogSeverity.Error, services.Redactor.Redact(e.Message)); } }
            if (hookEvents is not null) { try { await hookEvents; } catch (Exception e) when (e is not OutOfMemoryException) { services.Log.Publish(profile.Id, LogSource.BuildPane, LogSeverity.Error, services.Redactor.Redact(e.Message)); } }
            // Late saves replace lastSave, so read it only after they have all been queued.
            Task pending;
            lock (gate) pending = Task.WhenAll(lateSaves);
            await pending;
            lock (gate) pending = lastSave;
            await pending;
            lock (gate)
            {
                loop = null;
                if (restart && !stopping && !paused) { restart = false; failures = 0; lifetime = new(); var next = lifetime.Token; bool acquire = lease is null; loop = Task.Run(() => RunAsync(next, acquire), CancellationToken.None); }
                else
                {
                    if (paused) Set(RunnerStatus.Paused);
                    else if (stopping || cancellationToken.IsCancellationRequested) Set(RunnerStatus.Stopped);
                    lease?.Dispose(); lease = null;
                }
            }
        }
    }

    /// <summary>
    /// A listener interrupted during its only job keeps its local configuration. That blocks registering again, and a later
    /// start would use a registration that GitHub has already dropped, so remove it even when stopping or pausing. This does not
    /// contact GitHub, which can still list the runner if the listener was killed.
    /// </summary>
    private async Task RemoveUsedRegistrationAsync()
    {
        try { if (services.Registrar.IsRegistered(profile)) await services.Registrar.UnregisterAsync(profile, null, CancellationToken.None); }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        { services.Log.Publish(profile.Id, LogSource.BuildPane, LogSeverity.Error, "Could not remove the used registration: " + services.Redactor.Redact(exception.Message)); }
        lock (gate) usedRegistration = false;
    }

    private async Task ConsumeAsync(IManagedProcess child, CancellationToken cancellationToken)
    {
        try
        {
            await foreach (ProcessOutputLine line in child.ReadOutputAsync(cancellationToken))
            {
                services.Log.Publish(profile.Id, line.IsError ? LogSource.Stderr : LogSource.Stdout, line.IsError ? LogSeverity.Warning : LogSeverity.Info, line.Text);
                lock (gate) if (state.CurrentJob is not null)
                {
                    state = state with { LastOutputAt = services.Time.GetUtcNow() };
                    capture?.Add(line.Text, line.IsError ? LogSeverity.Warning : LogSeverity.Info, services.Redactor);
                }
                RunnerSignal? signal = services.Parser.ParseOutput(line.Text);
                if (signal is null) continue;
                Apply(signal);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
    }

    private void Apply(RunnerSignal signal)
    {
        lock (gate)
        {
            if (signal is RunnerVersionSignal version) { state = state with { RunnerVersion = version.Version }; return; }
            if (signal is RegistrationLostSignal lost) { registrationLost = true; Set(RunnerStatus.NeedsRegistration, services.Redactor.Redact(lost.Message)); return; }
            if (signal is ListeningSignal) { healthy = services.Time.GetUtcNow(); if (state.Status is RunnerStatus.Starting or RunnerStatus.Reconnecting) Set(RunnerStatus.Listening); return; }
            if (signal is ConnectionLostSignal) { if (cancelingJob is null && state.Status != RunnerStatus.Busy && state.Status != RunnerStatus.Draining) Set(RunnerStatus.Reconnecting); return; }
            if (signal is ReconnectedSignal) { if (state.Status == RunnerStatus.Reconnecting) Set(RunnerStatus.Listening); return; }
            if (signal is JobStartedSignal started)
            {
                if (paused) return;
                jobCancellation?.Cancel();
                jobCancellation?.Dispose();
                workerResult = null;
                JobExecution job = new() { Id = Guid.NewGuid(), RunnerId = profile.Id, JobName = services.Redactor.Redact(started.JobName), StartedAt = signal.Timestamp ?? services.Time.GetUtcNow() };
                capture = new();
                state = state with { CurrentJob = job, LastOutputAt = services.Time.GetUtcNow() }; Set(cancelingJob is null ? RunnerStatus.Busy : RunnerStatus.Stopping);
                jobCancellation = new();
                diagnostics = ObserveDiagnosticsAsync(job, capture, jobCancellation.Token);
                hookEvents = ObserveHooksAsync(job, capture, jobCancellation.Token);
                return;
            }
            if (signal is JobCompletedSignal completed && state.CurrentJob is not null)
            {
                Complete(state.CurrentJob, completed.Result, signal.Timestamp ?? services.Time.GetUtcNow());
                if (cancelingJob is not null) Set(RunnerStatus.Stopping);
                else if (paused) { Interrupt(); }
                else if (restart) { Set(RunnerStatus.Stopping); Interrupt(); }
                else if (stopping) { Set(RunnerStatus.Stopping); Interrupt(); }
                else Set(profile.Ephemeral ? RunnerStatus.Recycling : RunnerStatus.Listening);
            }
        }
    }

    private void Complete(JobExecution job, JobResult result, DateTimeOffset time)
    {
        job = job with { CompletedAt = time, Result = result };
        if (result is not (JobResult.Succeeded or JobResult.SucceededWithIssues))
        {
            if (job.RunUrl is null && job.Repository is not null && job.RunId is > 0) job = job with { RunUrl = RunUrl(job.Repository, job.RunId.Value) };
            job = job with { FailingStep = job.Steps.FirstOrDefault(step => step.Status == StepStatus.Failed)?.Name ??
                (result == JobResult.Canceled ? job.Steps.FirstOrDefault(step => step.Status == StepStatus.Canceled)?.Name : null),
                LogExcerpt = capture?.Excerpt(services.Redactor) ?? "No job output was captured." };
        }
        job = job with { Saved = services.Minutes.Estimate(job, multipliers, prices ?? new()) };
        if (capture is not null) capture.Job = job;
        state = state with { CurrentJob = null, LastJob = job };
        jobFinished = true;
        QueueSave(job);
    }

    private string? RunUrl(string repository, long run)
    {
        string[] parts = repository.Split('/');
        if (parts.Length != 2 || parts.Any(part => string.IsNullOrWhiteSpace(part) || part is "." or ".." || part.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not '_' and not '-' and not '.')) || run <= 0 ||
            !Uri.TryCreate(profile.GitHubUrl, UriKind.Absolute, out Uri? uri) || uri.Scheme is not ("http" or "https") || !string.IsNullOrEmpty(uri.UserInfo)) return null;
        return new Uri(uri.AbsoluteUri.TrimEnd('/') + "/" + string.Join('/', parts.Select(Uri.EscapeDataString)) + "/actions/runs/" + run.ToString(System.Globalization.CultureInfo.InvariantCulture)).AbsoluteUri;
    }

    private void QueueSave(JobExecution job)
    {
        Task previous = lastSave;
        lastSave = SaveAfterAsync(previous, job);
    }

    private async Task SaveAfterAsync(Task previous, JobExecution job)
    {
        await previous;
        await SaveAsync(job);
    }

    private async Task ObserveHooksAsync(JobExecution job, JobLogCapture jobCapture, CancellationToken token)
    {
        bool started = false;
        try
        {
            await foreach (HookEvent value in services.HookEvents.ReadAllAsync(profile.Id, token))
            {
                if (value.Kind != HookEventKind.JobStarted || started) continue;
                if (job.StartedAt - DateTimeOffset.MinValue >= TimeSpan.FromSeconds(5) &&
                    value.Timestamp < job.StartedAt - TimeSpan.FromSeconds(5)) continue;
                lock (gate)
                {
                    JobExecution? current = state.CurrentJob?.Id == job.Id ? state.CurrentJob : state.LastJob?.Id == job.Id ? state.LastJob : null;
                    if (current is not null)
                    {
                        started = true;
                        string? repository = Clean(value.Repository);
                        current = current with { Repository = repository, Workflow = Clean(value.Workflow), JobKey = Clean(value.Job),
                            RunId = long.TryParse(value.RunId, out long run) ? run : null, RunNumber = long.TryParse(value.RunNumber, out long number) ? number : null,
                            Branch = Clean(value.RefName), CommitSha = Clean(value.Sha), Actor = Clean(value.Actor) };
                        if (repository is not null && current.RunId is > 0) current = current with { RunUrl = RunUrl(repository, current.RunId.Value) };
                        if (state.CurrentJob?.Id == job.Id) state = state with { CurrentJob = current };
                        else
                        {
                            jobCapture.Job = current;
                            state = state with { LastJob = current };
                            QueueSave(current);
                        }
                        if (!string.IsNullOrWhiteSpace(repository) && visibilityJobs.TryAdd(job.Id, jobCapture))
                            _ = ObserveVisibilityAsync(job.Id, repository);
                    }
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private async Task ObserveVisibilityAsync(Guid id, string repository)
    {
        for (int attempt = 0; ; attempt++)
        {
            RepositoryVisibility visibility = await services.GetRepositoryVisibilityAsync(repository, profile.GitHubUrl);
            lock (gate)
            {
                if (!visibilityJobs.TryGetValue(id, out JobLogCapture? jobCapture)) return;
                if (visibility != RepositoryVisibility.Unknown)
                {
                    visibilityJobs.Remove(id);
                    if (state.CurrentJob?.Id == id)
                        state = state with { CurrentJob = state.CurrentJob with { Visibility = visibility } };
                    if (jobCapture.Job is not JobExecution job) return;
                    // Late diagnostics may have added lines or masks since the job completed.
                    job = job with { Visibility = visibility, LogExcerpt = job.LogExcerpt is null ? null : jobCapture.Excerpt(services.Redactor) };
                    job = job with { Saved = services.Minutes.Estimate(job, multipliers, prices ?? new()) };
                    jobCapture.Job = job;
                    if (state.LastJob?.Id == id) state = state with { LastJob = job };
                    QueueSave(job);
                    return;
                }
                if (attempt == 2) { visibilityJobs.Remove(id); return; }
            }
            await Task.Delay(TimeSpan.FromSeconds(1), services.Time);
        }
    }

    private async Task ObserveDiagnosticsAsync(JobExecution job, JobLogCapture jobCapture, CancellationToken token)
    {
        IJobLogWriter? file = null;
        bool opened = false;
        try
        {
            await foreach (RunnerSignal signal in services.Tailer.TailAsync(profile.InstallDirectory, job.StartedAt, token))
            {
                if (signal is StepOutputSignal output)
                {
                    services.Log.Publish(profile.Id, LogSource.Step, output.Severity, output.Text, output.Timestamp);
                    IReadOnlyList<string> lines;
                    lock (gate) lines = jobCapture.Add(output.Text, output.Severity, services.Redactor);
                    if (!opened && services.JobLogs is not null) file = await services.JobLogs.CreateAsync(job, CancellationToken.None);
                    opened = true;
                    foreach (string line in lines) file?.Write(output.Timestamp ?? services.Time.GetUtcNow(), line);
                }
                lock (gate)
                {
                    bool live = state.CurrentJob?.Id == job.Id;
                    bool last = state.LastJob?.Id == job.Id;
                    if (!live && !last) continue;
                    if (live && signal is (StepOutputSignal or StepStartedSignal or StepCompletedSignal)) state = state with { LastOutputAt = services.Time.GetUtcNow() };
                    if (live && signal is WorkerJobResultSignal result) workerResult = result.Result;
                    JobExecution current = live ? state.CurrentJob! : state.LastJob!;
                    if (signal is StepStartedSignal start)
                        current = current with { Steps = [.. current.Steps, new JobStep(start.Number, Clean(start.Name)!, StepStatus.Running, start.Timestamp ?? services.Time.GetUtcNow())] };
                    if (signal is StepCompletedSignal end)
                        current = current with { Steps = current.Steps.Select(step => step.Number == end.Number ? step with { Status = end.Status, CompletedAt = end.Timestamp ?? services.Time.GetUtcNow() } : step).ToArray() };
                    if (last && current.Result is not (JobResult.Succeeded or JobResult.SucceededWithIssues))
                    {
                        current = current with { FailingStep = current.Steps.FirstOrDefault(step => step.Status == StepStatus.Failed)?.Name ??
                            (current.Result == JobResult.Canceled ? current.Steps.FirstOrDefault(step => step.Status == StepStatus.Canceled)?.Name : null),
                            LogExcerpt = jobCapture.Excerpt(services.Redactor) };
                        jobCapture.Job = current;
                        state = state with { LastJob = current };
                        if (signal is StepOutputSignal or StepStartedSignal or StepCompletedSignal) QueueLateSave(current, jobCapture);
                    }
                    else if (last && signal is (StepStartedSignal or StepCompletedSignal))
                    {
                        // The end of the last steps is often read after the runner reported the job's result.
                        jobCapture.Job = current;
                        state = state with { LastJob = current };
                        QueueLateSave(current, jobCapture);
                    }
                    else if (live) state = state with { CurrentJob = current };
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally { file?.Dispose(); }
    }

    private void QueueLateSave(JobExecution job, JobLogCapture jobCapture)
    {
        if (jobCapture.PendingSave is not null) return;
        lateSaves.RemoveAll(task => task.IsCompleted);
        jobCapture.PendingSave = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromMilliseconds(250), services.Time);
            lock (gate)
            {
                jobCapture.PendingSave = null;
                JobExecution current = jobCapture.Job ?? job;
                if (current.Result is not (JobResult.Succeeded or JobResult.SucceededWithIssues)) current = current with { LogExcerpt = jobCapture.Excerpt(services.Redactor) };
                jobCapture.Job = current;
                if (state.LastJob?.Id == job.Id) state = state with { LastJob = current };
                QueueSave(current);
            }
        });
        lateSaves.Add(jobCapture.PendingSave);
    }

    private string? Clean(string? value) => value is null ? null : services.Redactor.Redact(value);

    private async Task SaveAsync(JobExecution job)
    {
        try { await services.History.SaveAsync(job); }
        catch (Exception exception) when (exception is not OutOfMemoryException) { services.Log.Publish(profile.Id, LogSource.BuildPane, LogSeverity.Error, services.Redactor.Redact(exception.Message)); }
    }

    private void Interrupt() => Interrupt(TimeSpan.FromSeconds(30));

    private void Interrupt(TimeSpan timeout)
    {
        IManagedProcess? child = process;
        if (child is null) return;
        try
        {
            bool interrupted = child.Interrupt();
            if (!interrupted && child.Completion.IsCompleted) return;
            _ = KillAfterTimeoutAsync(child, timeout);
        }
        catch (InvalidOperationException) { _ = KillAfterTimeoutAsync(child, timeout); }
    }

    private async Task WaitForCleaningAsync(CancellationToken token)
    {
        while (true)
        {
            using IDisposable? cleaning = services.Lock.TryAcquireCleaning(profile);
            if (cleaning is not null) return;
            await Task.Delay(TimeSpan.FromMilliseconds(100), services.Time, token);
        }
    }

    private async Task KillAfterTimeoutAsync(IManagedProcess child, TimeSpan timeout)
    {
        try
        {
            await child.Completion.WaitAsync(timeout, services.Time);
        }
        catch (TimeoutException) { child.KillTree(); }
    }

    private async Task UpdateAsync(CancellationToken cancellationToken)
    {
        string marker = Path.Combine(profile.InstallDirectory, "update.finished");
        for (int i = 0; i < 30; i++)
        {
            if (File.Exists(marker)) { File.Delete(marker); return; }
            await Task.Delay(TimeSpan.FromSeconds(1), services.Time, cancellationToken);
        }
        services.Log.Publish(profile.Id, LogSource.BuildPane, LogSeverity.Warning, "Runner self-update did not finish within 30 seconds; restarting the listener.");
    }

    private void Set(RunnerStatus status, string? message = null, DateTimeOffset? retry = null)
    {
        lock (gate) state = WithHold(state with { Status = status, ChangedAt = services.Time.GetUtcNow(), Message = message, NextRetryAt = retry, ConsecutiveFailures = failures, Hold = null });
    }

    private RunnerState WithHold(RunnerState value)
    {
        RunnerHold? shown = !userPaused && !stopping && value.Status is (RunnerStatus.Paused or RunnerStatus.Draining) ? maintenance ?? hold : null;
        return value with { Hold = shown, Message = shown?.Text ?? (value.Hold is not null && value.Message == value.Hold.Text ? null : value.Message) };
    }
}
