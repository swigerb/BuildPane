using BuildPane.Core.Abstractions;
using BuildPane.Core.Models;

namespace BuildPane.Runner.Supervision;

public sealed class RunnerSupervisor(RunnerProfile profile, MinuteMultipliers multipliers, SupervisorServices services) : IRunnerSupervisor
{
    private readonly object gate = new();
    private RunnerState state = new() { RunnerId = profile.Id, Name = profile.Name, Target = profile.Target, Status = RunnerStatus.Stopped, ChangedAt = services.Time.GetUtcNow(), Labels = profile.Labels, Ephemeral = profile.Ephemeral };
    private Task? loop;
    private CancellationTokenSource? lifetime;
    private IDisposable? lease;
    private IManagedProcess? process;
    private bool stopping;
    private bool restart;
    private bool jobFinished;
    private bool registrationLost;
    private int failures;
    private DateTimeOffset? healthy;
    private CancellationTokenSource? jobCancellation;
    private Task? diagnostics;
    private Task? hookEvents;
    private readonly List<Task> saves = [];
    private Task lastSave = Task.CompletedTask;
    private readonly Dictionary<Guid, JobExecution> visibilityJobs = [];
    private JobResult? workerResult;

    public RunnerProfile Profile => profile;
    public RunnerState State { get { lock (gate) return state; } }

    public Task StartAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (gate)
        {
            if (loop is not null && !loop.IsCompleted) return Task.CompletedTask;
            lease = services.Lock.TryAcquireRunner(profile);
            if (lease is null) { Set(RunnerStatus.Faulted, "Another process is supervising this runner."); return Task.CompletedTask; }
            stopping = false;
            restart = false;
            jobFinished = false;
            registrationLost = false;
            failures = 0;
            lifetime = new();
            var token = lifetime.Token;
            loop = Task.Run(() => RunAsync(token), CancellationToken.None);
        }
        return Task.CompletedTask;
    }

    public async Task StopAsync(StopMode mode, CancellationToken cancellationToken = default)
    {
        lock (gate)
        {
            stopping = true;
            restart = false;
            if (state.Status == RunnerStatus.Stopped && (loop is null || loop.IsCompleted)) return;
            if (state.CurrentJob is not null && state.CurrentJob.CompletedAt is null && mode == StopMode.Drain) { Set(RunnerStatus.Draining); }
            else if (state.Status == RunnerStatus.Draining && mode == StopMode.CancelJobs) { Set(RunnerStatus.Stopping); Interrupt(); }
            else if (process is not null) { Set(RunnerStatus.Stopping); Interrupt(); }
            else lifetime?.Cancel();
            if (state.Status is RunnerStatus.Faulted or RunnerStatus.NeedsRegistration)
            {
                Set(RunnerStatus.Stopped);
            }
        }
        Task? running;
        lock (gate) running = loop;
        if (running is not null) await running.WaitAsync(cancellationToken);
    }

    public async Task RestartAsync(CancellationToken cancellationToken = default)
    {
        bool active;
        lock (gate)
        {
            if (stopping) return;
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
            if (loop is not null && !loop.IsCompleted) restart = true;
            else { restart = false; }
            active = restart;
        }
        if (active) { lock (gate) Interrupt(); return; }
        await StartAsync(cancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync(StopMode.CancelJobs);
        lease?.Dispose();
        lifetime?.Dispose();
    }

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (true)
            {
                lock (gate) if (stopping) break;
                if (profile.Ephemeral && (jobFinished || !services.Registrar.IsRegistered(profile)))
                {
                    Set(RunnerStatus.Recycling);
                    try
                    {
                        SecretValue token = await services.GitHub.CreateRunnerTokenAsync(RunnerTokenKind.Registration, profile.Scope, profile.Target, profile.GitHubUrl, cancellationToken);
                        await services.Registrar.RegisterAsync(profile, token, true, cancellationToken);
                    }
                    catch (RegistrationTokenRequiredException exception) { Set(RunnerStatus.NeedsRegistration, services.Redactor.Redact(exception.Message)); break; }
                    jobFinished = false;
                }
                lock (gate) if (stopping) break;
                Set(RunnerStatus.Starting);
                var environment = new Dictionary<string, string?>(StringComparer.Ordinal) { ["ACTIONS_RUNNER_RETURN_VERSION_DEPRECATED_EXIT_CODE"] = "1", ["GH_TOKEN"] = null, ["GITHUB_TOKEN"] = null };
                foreach (string key in Environment.GetEnvironmentVariables().Keys.Cast<string>().Where(key => key.StartsWith("ACTIONS_RUNNER_INPUT_", StringComparison.OrdinalIgnoreCase))) environment[key] = null;
                bool windows = OperatingSystem.IsWindows();
                string executable = Path.Combine(profile.InstallDirectory, "bin", windows ? "Runner.Listener.exe" : "Runner.Listener");
                IManagedProcess? child;
                lock (gate)
                {
                    if (stopping) break;
                    cancellationToken.ThrowIfCancellationRequested();
                    child = services.Processes.Start(new(executable, ["run"]) { WorkingDirectory = profile.InstallDirectory, Environment = environment });
                    process = child; registrationLost = false; state = state with { ProcessId = child.Id, StartedAt = services.Time.GetUtcNow() };
                }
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
                lock (gate)
                {
                    if (state.CurrentJob is { CompletedAt: null } open) Complete(open, workerResult ?? JobResult.Unknown, services.Time.GetUtcNow());
                    if (stopping) break;
                    if (restart) { restart = false; continue; }
                }
                if (registrationLost) { Set(RunnerStatus.NeedsRegistration); break; }
                if (code == 0 && profile.Ephemeral && jobFinished) continue;
                if (code == 0 && profile.Ephemeral && !jobFinished) { Set(RunnerStatus.Stopped); break; }
                if (code is 3 or 4) { Set(RunnerStatus.Updating); await UpdateAsync(cancellationToken); continue; }
                if (code == 1 && state.Status == RunnerStatus.NeedsRegistration) { Set(RunnerStatus.NeedsRegistration); break; }
                if (code is 1 or 5 or 7) { Set(RunnerStatus.Faulted, code == 7 ? "Runner version is too old; run buildpane runner update." : $"Runner exited with code {code}."); break; }
                if ((code == 0 && !profile.Ephemeral) || code is 2 || code > 7 || code < 0)
                {
                    if (services.Time.GetUtcNow() - start >= TimeSpan.FromMinutes(5)) failures = 0;
                    int exponent = Math.Min(failures++, 8);
                    double delay = Math.Min(300, Math.Pow(2, exponent));
                    if (failures > 1) delay = Math.Min(300, delay + delay * (Random.Shared.NextDouble() * 0.2 - 0.1));
                    DateTimeOffset retry = services.Time.GetUtcNow().AddSeconds(delay);
                    Set(RunnerStatus.BackingOff, "Runner exited; retrying.", retry);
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
            Task[] pending;
            lock (gate) pending = saves.ToArray();
            await Task.WhenAll(pending);
            if (restart && !stopping) { restart = false; failures = 0; lifetime = new(); var next = lifetime.Token; loop = Task.Run(() => RunAsync(next), CancellationToken.None); }
            else
            {
                if (stopping || cancellationToken.IsCancellationRequested) Set(RunnerStatus.Stopped);
                lease?.Dispose(); lease = null;
            }
        }
    }

    private async Task ConsumeAsync(IManagedProcess child, CancellationToken cancellationToken)
    {
        try
        {
            await foreach (ProcessOutputLine line in child.ReadOutputAsync(cancellationToken))
            {
                services.Log.Publish(profile.Id, line.IsError ? LogSource.Stderr : LogSource.Stdout, line.IsError ? LogSeverity.Warning : LogSeverity.Info, line.Text);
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
            if (signal is ConnectionLostSignal) { if (state.Status != RunnerStatus.Busy && state.Status != RunnerStatus.Draining) Set(RunnerStatus.Reconnecting); return; }
            if (signal is ReconnectedSignal) { if (state.Status == RunnerStatus.Reconnecting) Set(RunnerStatus.Listening); return; }
            if (signal is JobStartedSignal started)
            {
                jobCancellation?.Cancel();
                jobCancellation?.Dispose();
                workerResult = null;
                JobExecution job = new() { Id = Guid.NewGuid(), RunnerId = profile.Id, JobName = services.Redactor.Redact(started.JobName), StartedAt = signal.Timestamp ?? services.Time.GetUtcNow() };
                state = state with { CurrentJob = job }; Set(RunnerStatus.Busy);
                jobCancellation = new();
                diagnostics = ObserveDiagnosticsAsync(job, jobCancellation.Token);
                hookEvents = ObserveHooksAsync(job, jobCancellation.Token);
                return;
            }
            if (signal is JobCompletedSignal completed && state.CurrentJob is not null)
            {
                Complete(state.CurrentJob, completed.Result, signal.Timestamp ?? services.Time.GetUtcNow());
                if (restart) { Set(RunnerStatus.Stopping); Interrupt(); }
                else if (stopping) { Set(RunnerStatus.Stopping); Interrupt(); }
                else Set(profile.Ephemeral ? RunnerStatus.Recycling : RunnerStatus.Listening);
            }
        }
    }

    private void Complete(JobExecution job, JobResult result, DateTimeOffset time)
    {
        job = job with { CompletedAt = time, Result = result };
        job = job with { Saved = services.Minutes.Estimate(job, multipliers) };
        state = state with { CurrentJob = null, LastJob = job };
        jobFinished = true;
        if (visibilityJobs.ContainsKey(job.Id)) visibilityJobs[job.Id] = job;
        QueueSave(job);
    }

    private void QueueSave(JobExecution job)
    {
        Task previous = lastSave;
        lastSave = SaveAfterAsync(previous, job);
        saves.Add(lastSave);
    }

    private async Task SaveAfterAsync(Task previous, JobExecution job)
    {
        await previous;
        await SaveAsync(job);
    }

    private async Task ObserveHooksAsync(JobExecution job, CancellationToken token)
    {
        try
        {
            await foreach (HookEvent value in services.HookEvents.ReadAllAsync(profile.Id, token))
            {
                if (value.Kind != HookEventKind.JobStarted) continue;
                lock (gate)
                {
                    JobExecution? current = state.CurrentJob?.Id == job.Id ? state.CurrentJob : state.LastJob?.Id == job.Id ? state.LastJob : null;
                    if (current is not null)
                    {
                        string? repository = Clean(value.Repository);
                        current = current with { Repository = repository, Workflow = Clean(value.Workflow), JobKey = Clean(value.Job),
                            RunId = long.TryParse(value.RunId, out long run) ? run : null, RunNumber = long.TryParse(value.RunNumber, out long number) ? number : null,
                            Branch = Clean(value.RefName), CommitSha = Clean(value.Sha), Actor = Clean(value.Actor) };
                        if (state.CurrentJob?.Id == job.Id) state = state with { CurrentJob = current };
                        else
                        {
                            state = state with { LastJob = current };
                            QueueSave(current);
                        }
                        if (!string.IsNullOrWhiteSpace(repository) && visibilityJobs.TryAdd(job.Id, current))
                            _ = ObserveVisibilityAsync(job.Id, repository);
                    }
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private async Task ObserveVisibilityAsync(Guid id, string repository)
    {
        RepositoryVisibility visibility = await services.GetRepositoryVisibilityAsync(repository, profile.GitHubUrl);
        lock (gate)
        {
            if (!visibilityJobs.Remove(id, out JobExecution? job) || visibility == RepositoryVisibility.Unknown) return;
            if (state.CurrentJob?.Id == id)
                state = state with { CurrentJob = state.CurrentJob with { Visibility = visibility } };
            if (state.LastJob?.Id == id)
                state = state with { LastJob = state.LastJob with { Visibility = visibility, Saved = services.Minutes.Estimate(state.LastJob with { Visibility = visibility }, multipliers) } };
            if (job.CompletedAt is not null)
            {
                job = job with { Visibility = visibility };
                QueueSave(job with { Saved = services.Minutes.Estimate(job, multipliers) });
            }
        }
    }

    private async Task ObserveDiagnosticsAsync(JobExecution job, CancellationToken token)
    {
        try
        {
            await foreach (RunnerSignal signal in services.Tailer.TailAsync(profile.InstallDirectory, job.StartedAt, token))
            {
                if (signal is StepOutputSignal output) services.Log.Publish(profile.Id, LogSource.Step, output.Severity, output.Text, output.Timestamp);
                lock (gate)
                {
                    if (state.CurrentJob?.Id != job.Id) continue;
                    if (signal is WorkerJobResultSignal result) workerResult = result.Result;
                    if (signal is StepStartedSignal start)
                        state = state with { CurrentJob = state.CurrentJob with { Steps = [.. state.CurrentJob.Steps, new JobStep(start.Number, Clean(start.Name)!, StepStatus.Running, start.Timestamp ?? services.Time.GetUtcNow())] } };
                    if (signal is StepCompletedSignal end)
                        state = state with { CurrentJob = state.CurrentJob with { Steps = state.CurrentJob.Steps.Select(step => step.Number == end.Number ? step with { Status = end.Status, CompletedAt = end.Timestamp ?? services.Time.GetUtcNow() } : step).ToArray() } };
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private string? Clean(string? value) => value is null ? null : services.Redactor.Redact(value);

    private async Task SaveAsync(JobExecution job)
    {
        try { await services.History.SaveAsync(job); }
        catch (Exception exception) when (exception is not OutOfMemoryException) { services.Log.Publish(profile.Id, LogSource.BuildPane, LogSeverity.Error, services.Redactor.Redact(exception.Message)); }
    }

    private void Interrupt()
    {
        IManagedProcess? child = process;
        if (child is null) return;
        try
        {
            bool interrupted = child.Interrupt();
            if (!interrupted && child.Completion.IsCompleted) return;
            _ = KillAfterTimeoutAsync(child);
        }
        catch (InvalidOperationException) { _ = KillAfterTimeoutAsync(child); }
    }

    private async Task KillAfterTimeoutAsync(IManagedProcess child)
    {
        try
        {
            await child.Completion.WaitAsync(TimeSpan.FromSeconds(30), services.Time);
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
        lock (gate) state = state with { Status = status, ChangedAt = services.Time.GetUtcNow(), Message = message, NextRetryAt = retry, ConsecutiveFailures = failures };
    }
}
