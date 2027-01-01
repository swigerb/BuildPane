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
    public async Task Pause_drains_active_job_and_resume_cancels_the_pending_pause()
    {
        string root = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        try
        {
            var paths = new AppPaths(root);
            var profile = new RunnerProfile { Id = "r", Name = "R", Scope = RunnerScope.Repository, Target = "o/r", InstallDirectory = Path.Combine(root, "r") };
            Directory.CreateDirectory(profile.InstallDirectory);
            var child = new Child(0, ["Running job: build"], hold: true);
            await using var supervisor = new RunnerSupervisor(profile, new(), Services(paths) with { Processes = new Processes(child) });
            await supervisor.StartAsync(TestContext.Current.CancellationToken);
            await UntilAsync(() => supervisor.State.Status == RunnerStatus.Busy);
            await supervisor.SetPausedAsync(true, TestContext.Current.CancellationToken);
            Assert.Equal(RunnerStatus.Draining, supervisor.State.Status);
            Assert.Equal(0, child.Interrupts);
            await supervisor.SetPausedAsync(false, TestContext.Current.CancellationToken);
            Assert.Equal(RunnerStatus.Busy, supervisor.State.Status);
            await supervisor.SetPausedAsync(true, TestContext.Current.CancellationToken);
            child.Publish("Job build completed with result: Succeeded");
            child.Finish(0);
            await UntilAsync(() => supervisor.State.Status == RunnerStatus.Paused);
            Assert.Equal(1, child.Interrupts);
            await supervisor.RestartAsync(TestContext.Current.CancellationToken);
            Assert.Equal(RunnerStatus.Paused, supervisor.State.Status);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Cancel_ends_only_the_named_job_and_the_runner_listens_again()
    {
        await WithRunnerAsync(async (profile, services) =>
        {
            var first = new Child(0, ["Listening for Jobs", "Running job: build"], hold: true) { IgnoresInterrupt = true };
            var second = new Child(0, ["Listening for Jobs"], hold: true);
            var processes = new Processes(first, second);
            await using var supervisor = new RunnerSupervisor(profile, new(), services with { Processes = processes });
            await supervisor.StartAsync(TestContext.Current.CancellationToken);
            await UntilAsync(() => supervisor.State.Status == RunnerStatus.Busy);
            Guid job = supervisor.State.CurrentJob!.Id;

            Assert.False((await supervisor.CancelJobAsync(Guid.NewGuid(), TestContext.Current.CancellationToken)).Accepted);
            Assert.Equal(0, first.Interrupts);
            Assert.Equal(RunnerStatus.Busy, supervisor.State.Status);

            Assert.True((await supervisor.CancelJobAsync(job, TestContext.Current.CancellationToken)).Accepted);
            Assert.True((await supervisor.CancelJobAsync(job, TestContext.Current.CancellationToken)).Accepted);
            await supervisor.RestartAsync(TestContext.Current.CancellationToken);
            Assert.Equal(RunnerStatus.Stopping, supervisor.State.Status);
            first.Publish("Job build completed with result: Canceled");
            await UntilAsync(() => supervisor.State.LastJob is not null);
            Assert.Equal(1, first.Interrupts);
            first.Finish(0);
            await UntilAsync(() => supervisor.State.Status == RunnerStatus.Listening);
            Assert.Equal(2, processes.Count);
            Assert.Equal(JobResult.Canceled, supervisor.State.LastJob!.Result);
            Assert.Equal(0, supervisor.State.ConsecutiveFailures);
            JobExecution saved = Assert.Single(await services.History.QueryAsync(new(), TestContext.Current.CancellationToken));
            Assert.Equal((job, JobResult.Canceled), (saved.Id, saved.Result));

            DashboardCommandResult idle = await supervisor.CancelJobAsync(cancellationToken: TestContext.Current.CancellationToken);
            Assert.False(idle.Accepted);
            Assert.Contains("no active job", idle.Message);
            Assert.Equal(0, second.Interrupts);
        });
    }

    [Theory]
    [InlineData(true, false, RunnerStatus.Paused)]
    [InlineData(false, true, RunnerStatus.Paused)]
    [InlineData(true, true, RunnerStatus.Listening)]
    public async Task Cancel_honors_a_pause_made_before_or_after_it(bool pauseBefore, bool toggleAfter, RunnerStatus expected)
    {
        await WithRunnerAsync(async (profile, services) =>
        {
            var first = new Child(0, ["Running job: build"], hold: true) { IgnoresInterrupt = true };
            var processes = new Processes(first, new Child(0, ["Listening for Jobs"], hold: true));
            await using var supervisor = new RunnerSupervisor(profile, new(), services with { Processes = processes });
            await supervisor.StartAsync(TestContext.Current.CancellationToken);
            await UntilAsync(() => supervisor.State.Status == RunnerStatus.Busy);
            if (pauseBefore)
            {
                await supervisor.SetPausedAsync(true, TestContext.Current.CancellationToken);
                Assert.Equal(RunnerStatus.Draining, supervisor.State.Status);
            }
            Assert.True((await supervisor.CancelJobAsync(cancellationToken: TestContext.Current.CancellationToken)).Accepted);
            if (toggleAfter) await supervisor.SetPausedAsync(!pauseBefore, TestContext.Current.CancellationToken);
            Assert.Equal(RunnerStatus.Stopping, supervisor.State.Status);
            first.Publish("Job build completed with result: Canceled");
            await UntilAsync(() => supervisor.State.LastJob is not null);
            Assert.Equal(1, first.Interrupts);
            first.Finish(0);
            await UntilAsync(() => supervisor.State.Status == expected);
            Assert.Equal(expected == RunnerStatus.Paused ? 1 : 2, processes.Count);
            Assert.Equal(JobResult.Canceled, supervisor.State.LastJob!.Result);
        });
    }

    [Fact]
    public async Task Cancel_works_again_for_the_next_job_and_ignores_connection_noise()
    {
        await WithRunnerAsync(async (profile, services) =>
        {
            var first = new Child(0, ["Running job: one"], hold: true) { IgnoresInterrupt = true };
            var second = new Child(0, ["Running job: two"], hold: true);
            var processes = new Processes(first, second, new Child(0, ["Listening for Jobs"], hold: true));
            await using var supervisor = new RunnerSupervisor(profile, new(), services with { Processes = processes });
            await supervisor.StartAsync(TestContext.Current.CancellationToken);
            await UntilAsync(() => supervisor.State.Status == RunnerStatus.Busy);
            Assert.True((await supervisor.CancelJobAsync(cancellationToken: TestContext.Current.CancellationToken)).Accepted);
            first.Publish("Runner connect error: test. Retrying until reconnected.");
            first.Publish("Job one completed with result: Canceled");
            await UntilAsync(() => supervisor.State.LastJob is not null);
            Assert.Equal(RunnerStatus.Stopping, supervisor.State.Status);
            first.Finish(0);
            await UntilAsync(() => supervisor.State is { Status: RunnerStatus.Busy, CurrentJob.JobName: "two" });
            DashboardCommandResult again = await supervisor.CancelJobAsync(cancellationToken: TestContext.Current.CancellationToken);
            Assert.Equal(new DashboardCommandResult(true), again);
            Assert.Equal(1, second.Interrupts);
            await UntilAsync(() => supervisor.State.Status == RunnerStatus.Listening);
        });
    }

    [Theory]
    [InlineData(3, null, RunnerStatus.Updating)]
    [InlineData(0, "The runner no longer exists on the server. Cleaning up local configuration.", RunnerStatus.NeedsRegistration)]
    public async Task Cancel_does_not_hide_an_update_or_a_lost_registration(int code, string? line, RunnerStatus expected)
    {
        await WithRunnerAsync(async (profile, services) =>
        {
            var first = new Child(0, ["Running job: build"], hold: true) { IgnoresInterrupt = true };
            var processes = new Processes(first, new Child(0, ["Listening for Jobs"], hold: true));
            await using var supervisor = new RunnerSupervisor(profile, new(), services with { Processes = processes });
            await supervisor.StartAsync(TestContext.Current.CancellationToken);
            await UntilAsync(() => supervisor.State.Status == RunnerStatus.Busy);
            Assert.True((await supervisor.CancelJobAsync(cancellationToken: TestContext.Current.CancellationToken)).Accepted);
            if (line is not null) first.Publish(line);
            first.Finish(code);
            await UntilAsync(() => supervisor.State.LastJob is not null && supervisor.State.Status == expected);
            Assert.Equal(1, processes.Count);
        });
    }

    [Fact]
    public async Task Cancel_during_a_drain_lets_the_stop_finish()
    {
        await WithRunnerAsync(async (profile, services) =>
        {
            var processes = new Processes(new Child(0, ["Running job: build"], hold: true));
            await using var supervisor = new RunnerSupervisor(profile, new(), services with { Processes = processes });
            await supervisor.StartAsync(TestContext.Current.CancellationToken);
            await UntilAsync(() => supervisor.State.Status == RunnerStatus.Busy);
            Task stopping = supervisor.StopAsync(StopMode.Drain, TestContext.Current.CancellationToken);
            Assert.Equal(RunnerStatus.Draining, supervisor.State.Status);
            Assert.True((await supervisor.CancelJobAsync(cancellationToken: TestContext.Current.CancellationToken)).Accepted);
            await stopping.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            Assert.Equal(RunnerStatus.Stopped, supervisor.State.Status);
            Assert.Equal(1, processes.Count);
            Assert.Equal(JobResult.Canceled, supervisor.State.LastJob!.Result);
        });
    }

    [Fact]
    public async Task Cancel_kills_a_listener_that_ignores_the_interrupt_and_records_canceled_despite_a_failed_worker()
    {
        await WithRunnerAsync(async (profile, services) =>
        {
            var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(DateTimeOffset.UtcNow);
            var first = new Child(0, ["Running job: build"], hold: true) { IgnoresInterrupt = true };
            var processes = new Processes(first, new Child(0, ["Listening for Jobs"], hold: true));
            await using var supervisor = new RunnerSupervisor(profile, new(), services with { Processes = processes, Time = time, Tailer = new Tailer() });
            await supervisor.StartAsync(TestContext.Current.CancellationToken);
            await UntilAsync(() => supervisor.State.Status == RunnerStatus.Busy);
            Assert.True((await supervisor.CancelJobAsync(cancellationToken: TestContext.Current.CancellationToken)).Accepted);
            time.Advance(TimeSpan.FromSeconds(59));
            Assert.False(first.Killed);
            await UntilAsync(() => { time.Advance(TimeSpan.FromSeconds(1)); return supervisor.State.Status == RunnerStatus.Listening; });
            Assert.True(first.Killed);
            Assert.Equal(JobResult.Canceled, supervisor.State.LastJob!.Result);
        });
    }

    [Fact]
    public async Task Cancel_on_an_ephemeral_runner_with_a_pause_pending_registers_it_on_resume()
    {
        await WithRunnerAsync(async (profile, services) =>
        {
            var registrar = new Registrar();
            var processes = new Processes(new Child(0, ["Running job: build"], hold: true), new Child(0, ["Listening for Jobs"], hold: true));
            await using var supervisor = new RunnerSupervisor(profile with { Ephemeral = true }, new(), services with { Processes = processes, Registrar = registrar, GitHub = new GitHub() });
            await supervisor.StartAsync(TestContext.Current.CancellationToken);
            await UntilAsync(() => supervisor.State.Status == RunnerStatus.Busy);
            await supervisor.SetPausedAsync(true, TestContext.Current.CancellationToken);
            Assert.True((await supervisor.CancelJobAsync(cancellationToken: TestContext.Current.CancellationToken)).Accepted);
            await UntilAsync(() => supervisor.State.Status == RunnerStatus.Paused);
            Assert.False(registrar.Registered);
            await supervisor.SetPausedAsync(false, TestContext.Current.CancellationToken);
            await UntilAsync(() => supervisor.State.Status == RunnerStatus.Listening);
            Assert.Equal(2, registrar.Calls);
        });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Resume_while_the_used_registration_is_being_removed_is_not_lost(bool pauseBefore)
    {
        await WithRunnerAsync(async (profile, services) =>
        {
            var registrar = new Registrar { ReleaseRemoval = new(TaskCreationOptions.RunContinuationsAsynchronously) };
            var processes = new Processes(new Child(0, ["Running job: build"], hold: true), new Child(0, ["Listening for Jobs"], hold: true));
            await using var supervisor = new RunnerSupervisor(profile with { Ephemeral = true }, new(), services with { Processes = processes, Registrar = registrar, GitHub = new GitHub() });
            await supervisor.StartAsync(TestContext.Current.CancellationToken);
            await UntilAsync(() => supervisor.State.Status == RunnerStatus.Busy);
            if (pauseBefore) await supervisor.SetPausedAsync(true, TestContext.Current.CancellationToken);
            Assert.True((await supervisor.CancelJobAsync(cancellationToken: TestContext.Current.CancellationToken)).Accepted);
            await registrar.Removing.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            if (!pauseBefore) await supervisor.SetPausedAsync(true, TestContext.Current.CancellationToken);
            await supervisor.SetPausedAsync(false, TestContext.Current.CancellationToken);
            registrar.ReleaseRemoval.SetResult();
            await UntilAsync(() => supervisor.State.Status == RunnerStatus.Listening);
            Assert.Equal(2, registrar.Calls);
        });
    }

    [Fact]
    public async Task Cancel_on_an_ephemeral_runner_registers_it_again()
    {
        await WithRunnerAsync(async (profile, services) =>
        {
            var registrar = new Registrar();
            var processes = new Processes(new Child(0, ["Running job: build"], hold: true), new Child(0, ["Listening for Jobs"], hold: true));
            await using var supervisor = new RunnerSupervisor(profile with { Ephemeral = true }, new(), services with { Processes = processes, Registrar = registrar, GitHub = new GitHub() });
            await supervisor.StartAsync(TestContext.Current.CancellationToken);
            await UntilAsync(() => supervisor.State.Status == RunnerStatus.Busy);
            Assert.True((await supervisor.CancelJobAsync(cancellationToken: TestContext.Current.CancellationToken)).Accepted);
            await UntilAsync(() => supervisor.State.Status == RunnerStatus.Listening);
            Assert.Equal(2, processes.Count);
            Assert.Equal(2, registrar.Calls);
            Assert.Equal(JobResult.Canceled, supervisor.State.LastJob!.Result);
        });
    }

    private static async Task WithRunnerAsync(Func<RunnerProfile, SupervisorServices, Task> test)
    {
        string root = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        try
        {
            var profile = new RunnerProfile { Id = "r", Name = "R", Scope = RunnerScope.Repository, Target = "o/r", InstallDirectory = Path.Combine(root, "r") };
            Directory.CreateDirectory(profile.InstallDirectory);
            await test(profile, Services(new AppPaths(root)));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Paused_idle_runner_releases_lock_and_resumes_without_reloading()
    {
        string root = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        try
        {
            var paths = new AppPaths(root);
            var profile = new RunnerProfile { Id = "r", Name = "R", Scope = RunnerScope.Repository, Target = "o/r", InstallDirectory = Path.Combine(root, "r"), Paused = true };
            Directory.CreateDirectory(profile.InstallDirectory);
            var child = new Child(0, ["Listening for Jobs"], hold: true);
            var processes = new Processes(child);
            var services = Services(paths) with { Processes = processes };
            await using var supervisor = new RunnerSupervisor(profile, new(), services);
            await supervisor.StartAsync(TestContext.Current.CancellationToken);
            Assert.Equal(RunnerStatus.Paused, supervisor.State.Status);
            Assert.Equal(0, processes.Count);
            using (IDisposable? lease = services.Lock.TryAcquireRunner(profile)) Assert.NotNull(lease);
            await supervisor.SetPausedAsync(false, TestContext.Current.CancellationToken);
            await UntilAsync(() => supervisor.State.Status == RunnerStatus.Listening);
            await supervisor.SetPausedAsync(true, TestContext.Current.CancellationToken);
            await UntilAsync(() => supervisor.State.Status == RunnerStatus.Paused && processes.Count == 1);
            using (IDisposable? lease = services.Lock.TryAcquireRunner(profile)) Assert.NotNull(lease);
            await supervisor.StopAsync(StopMode.Drain, TestContext.Current.CancellationToken);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Resume_pause_resume_during_cleaning_reacquires_the_runner_lock_before_listening()
    {
        string root = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        try
        {
            var paths = new AppPaths(root);
            var profile = new RunnerProfile { Id = "r", Name = "R", Scope = RunnerScope.Repository, Target = "o/r",
                InstallDirectory = Path.Combine(root, "r"), Paused = true };
            Directory.CreateDirectory(profile.InstallDirectory);
            var processes = new Processes(new Child(0, ["Listening for Jobs"], hold: true));
            var services = Services(paths) with { Processes = processes };
            var other = new SupervisorLock(paths, Path.Combine(paths.DataDirectory, "locks"));
            await using var supervisor = new RunnerSupervisor(profile, new(), services);
            await supervisor.StartAsync(TestContext.Current.CancellationToken);
            using (IDisposable? cleaning = other.TryAcquireCleaning(profile))
            {
                Assert.NotNull(cleaning);
                await supervisor.SetPausedAsync(false, TestContext.Current.CancellationToken);
                Assert.Equal(RunnerStatus.Starting, supervisor.State.Status);
                await supervisor.SetPausedAsync(true, TestContext.Current.CancellationToken);
                Assert.Equal(RunnerStatus.Stopping, supervisor.State.Status);
                await supervisor.SetPausedAsync(false, TestContext.Current.CancellationToken);
                Assert.Contains(supervisor.State.Status, new[] { RunnerStatus.Stopping, RunnerStatus.Starting });
                Assert.Equal(0, processes.Count);
            }
            await UntilAsync(() => supervisor.State.Status == RunnerStatus.Listening);
            Assert.Equal(1, processes.Count);
            using (IDisposable? lease = other.TryAcquireRunner(profile)) Assert.Null(lease);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Repeated_resume_retries_a_failed_start_but_leaves_a_running_listener_alone()
    {
        string root = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        try
        {
            var paths = new AppPaths(root);
            var profile = new RunnerProfile { Id = "r", Name = "R", Scope = RunnerScope.Repository, Target = "o/r", InstallDirectory = Path.Combine(root, "r"), Paused = true };
            Directory.CreateDirectory(profile.InstallDirectory);
            var child = new Child(0, ["Listening for Jobs"], hold: true);
            var processes = new Processes(child);
            var services = Services(paths) with { Processes = processes };
            await using var supervisor = new RunnerSupervisor(profile, new(), services);
            await supervisor.StartAsync(TestContext.Current.CancellationToken);
            using (IDisposable? other = services.Lock.TryAcquireRunner(profile))
            {
                Assert.NotNull(other);
                await supervisor.SetPausedAsync(false, TestContext.Current.CancellationToken);
                Assert.Equal(RunnerStatus.Faulted, supervisor.State.Status);
            }
            await supervisor.SetPausedAsync(false, TestContext.Current.CancellationToken);
            await UntilAsync(() => supervisor.State.Status == RunnerStatus.Listening);
            await supervisor.SetPausedAsync(false, TestContext.Current.CancellationToken);
            Assert.Equal(RunnerStatus.Listening, supervisor.State.Status);
            Assert.Equal(0, child.Interrupts);
            Assert.Equal(1, processes.Count);
            await supervisor.StopAsync(StopMode.Drain, TestContext.Current.CancellationToken);
            await supervisor.SetPausedAsync(false, TestContext.Current.CancellationToken);
            Assert.Equal(RunnerStatus.Stopped, supervisor.State.Status);
            Assert.Equal(1, processes.Count);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Resume_arriving_while_faulted_runner_finishes_shutdown_restarts_it()
    {
        string root = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        try
        {
            var paths = new AppPaths(root);
            var profile = new RunnerProfile { Id = "r", Name = "R", Scope = RunnerScope.Repository, Target = "o/r", InstallDirectory = Path.Combine(root, "r") };
            Directory.CreateDirectory(profile.InstallDirectory);
            var tailer = new HeldTailer();
            var processes = new Processes(new Child(7, ["Running job: build"]), new Child(0, ["Listening for Jobs"], hold: true));
            await using var supervisor = new RunnerSupervisor(profile, new(), Services(paths) with { Processes = processes, Tailer = tailer });
            await supervisor.StartAsync(TestContext.Current.CancellationToken);
            await tailer.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            await UntilAsync(() => supervisor.State.Status == RunnerStatus.Faulted);
            await supervisor.SetPausedAsync(false, TestContext.Current.CancellationToken);
            Assert.Equal(1, processes.Count);
            tailer.Release.SetResult();
            await UntilAsync(() => supervisor.State.Status == RunnerStatus.Listening);
            Assert.Equal(2, processes.Count);
            await supervisor.StopAsync(StopMode.Drain, TestContext.Current.CancellationToken);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Pause_interrupts_backoff_releases_the_lock_and_resume_restarts()
    {
        string root = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        try
        {
            var paths = new AppPaths(root);
            var profile = new RunnerProfile { Id = "r", Name = "R", Scope = RunnerScope.Repository, Target = "o/r", InstallDirectory = Path.Combine(root, "r") };
            Directory.CreateDirectory(profile.InstallDirectory);
            var processes = new Processes(new Child(2, ["Listening for Jobs"]), new Child(0, ["Listening for Jobs"], hold: true));
            var services = Services(paths) with { Processes = processes };
            await using var supervisor = new RunnerSupervisor(profile, new(), services);
            await supervisor.StartAsync(TestContext.Current.CancellationToken);
            await UntilAsync(() => supervisor.State.Status == RunnerStatus.BackingOff);
            await supervisor.SetPausedAsync(true, TestContext.Current.CancellationToken);
            await UntilAsync(() => supervisor.State.Status == RunnerStatus.Paused);
            using (IDisposable? lease = services.Lock.TryAcquireRunner(profile)) Assert.NotNull(lease);
            await supervisor.SetPausedAsync(false, TestContext.Current.CancellationToken);
            await UntilAsync(() => supervisor.State.Status == RunnerStatus.Listening);
            Assert.Equal(2, processes.Count);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData(2)]
    [InlineData(6)]
    public async Task Exit_codes_that_ask_for_a_restart_wait_before_it(int code)
    {
        string root = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        try
        {
            var profile = new RunnerProfile { Id = "r", Name = "R", Scope = RunnerScope.Repository, Target = "o/r", InstallDirectory = Path.Combine(root, "r") };
            Directory.CreateDirectory(profile.InstallDirectory);
            var processes = new Processes(new Child(code, ["Listening for Jobs"]), new Child(0, ["Listening for Jobs"], hold: true));
            await using var supervisor = new RunnerSupervisor(profile, new(), Services(new AppPaths(root)) with { Processes = processes });
            await supervisor.StartAsync(TestContext.Current.CancellationToken);
            await UntilAsync(() => supervisor.State.Status == RunnerStatus.BackingOff);
            Assert.Equal(1, processes.Count);
            await UntilAsync(() => supervisor.State.Status == RunnerStatus.Listening);
            Assert.Equal(2, processes.Count);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task A_job_ended_by_a_forced_stop_counts_as_canceled()
    {
        string root = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        try
        {
            var profile = new RunnerProfile { Id = "r", Name = "R", Scope = RunnerScope.Repository, Target = "o/r", InstallDirectory = Path.Combine(root, "r") };
            Directory.CreateDirectory(profile.InstallDirectory);
            var processes = new Processes(new Child(0, ["Listening for Jobs", "Running job: build"], hold: true));
            await using var supervisor = new RunnerSupervisor(profile, new(), Services(new AppPaths(root)) with { Processes = processes });
            await supervisor.StartAsync(TestContext.Current.CancellationToken);
            await UntilAsync(() => supervisor.State.Status == RunnerStatus.Busy);
            await supervisor.StopAsync(StopMode.CancelJobs, TestContext.Current.CancellationToken);
            Assert.Equal(JobResult.Canceled, supervisor.State.LastJob?.Result);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Pause_during_registration_finishes_it_without_launching_and_resume_starts()
    {
        string root = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        try
        {
            var paths = new AppPaths(root);
            var profile = new RunnerProfile { Id = "r", Name = "R", Scope = RunnerScope.Repository, Target = "o/r", InstallDirectory = Path.Combine(root, "r"), Ephemeral = true };
            Directory.CreateDirectory(profile.InstallDirectory);
            var registrar = new Registrar { Block = true };
            var processes = new Processes(new Child(0, ["Listening for Jobs"], hold: true));
            var services = Services(paths) with { Processes = processes, Registrar = registrar, GitHub = new GitHub() };
            await using var supervisor = new RunnerSupervisor(profile, new(), services);
            await supervisor.StartAsync(TestContext.Current.CancellationToken);
            await registrar.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            await supervisor.SetPausedAsync(true, TestContext.Current.CancellationToken);
            Assert.Equal(0, processes.Count);
            registrar.Release.TrySetResult();
            await UntilAsync(() => supervisor.State.Status == RunnerStatus.Paused);
            Assert.True(registrar.Registered);
            Assert.Equal(0, processes.Count);
            using (IDisposable? lease = services.Lock.TryAcquireRunner(profile)) Assert.NotNull(lease);
            await supervisor.SetPausedAsync(false, TestContext.Current.CancellationToken);
            await UntilAsync(() => supervisor.State.Status == RunnerStatus.Listening);
            Assert.Equal(1, processes.Count);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Steps_that_end_after_the_job_result_are_saved()
    {
        string root = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        try
        {
            var paths = new AppPaths(root);
            var profile = new RunnerProfile { Id = "r", Name = "R", Scope = RunnerScope.Repository, Target = "o/r", InstallDirectory = Path.Combine(root, "r") };
            Directory.CreateDirectory(profile.InstallDirectory);
            var child = new Child(0, ["Running job: build"], hold: true);
            var tail = new ChannelTailer();
            var redactor = new SecretRedactor();
            redactor.AddSecret("hidden-value");
            var services = Services(paths) with { Processes = new Processes(child), Tailer = tail, Redactor = redactor, Log = new LogHub(redactor, TimeProvider.System) };
            await using var supervisor = new RunnerSupervisor(profile, new(), services);
            await supervisor.StartAsync(TestContext.Current.CancellationToken);
            await UntilAsync(() => supervisor.State.CurrentJob is not null);
            tail.Publish(new StepStartedSignal(null, 1, "test hidden-value"));
            await UntilAsync(() => supervisor.State.CurrentJob?.Steps.Count == 1);
            child.Publish("Job build completed with result: Succeeded");
            await UntilAsync(() => supervisor.State.LastJob?.Result == JobResult.Succeeded);
            tail.Publish(new StepCompletedSignal(null, 1, "test hidden-value", StepStatus.Succeeded));
            await UntilAsync(async () => (await services.History.QueryAsync(new() { IncludeSteps = true }, TestContext.Current.CancellationToken)).SingleOrDefault()?.Steps.SingleOrDefault()?.Status == StepStatus.Succeeded);
            JobExecution saved = Assert.Single(await services.History.QueryAsync(new() { IncludeSteps = true, IncludeExcerpt = true }, TestContext.Current.CancellationToken));
            Assert.Equal("test ***", Assert.Single(saved.Steps).Name);
            Assert.Null(saved.LogExcerpt);
            await supervisor.StopAsync(StopMode.CancelJobs, TestContext.Current.CancellationToken);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Failed_job_persists_redacted_late_diagnostics_step_and_live_run_url()
    {
        string root = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        try
        {
            var paths = new AppPaths(root);
            var profile = new RunnerProfile { Id = "r", Name = "R", Scope = RunnerScope.Repository, Target = "o/r", InstallDirectory = Path.Combine(root, "r") };
            Directory.CreateDirectory(profile.InstallDirectory);
            var child = new Child(0, ["Running job: build"], hold: true);
            var hooks = new Hooks();
            var tail = new ChannelTailer();
            var redactor = new SecretRedactor(2);
            var services = Services(paths) with { Processes = new Processes(child), HookEvents = hooks, Tailer = tail,
                Redactor = redactor, Log = new LogHub(redactor, TimeProvider.System) };
            var logs = new JobLogStore(paths, new BuildPane.Core.Configuration.JsonConfigStore(paths), services.Log, TimeProvider.System);
            paths.EnsureCreated();
            services = services with { JobLogs = logs };
            await using var supervisor = new RunnerSupervisor(profile, new(), services);
            await supervisor.StartAsync(TestContext.Current.CancellationToken);
            await UntilAsync(() => supervisor.State.CurrentJob is not null);
            hooks.Publish("o/r", "123");
            await UntilAsync(() => supervisor.State.CurrentJob?.RunUrl is not null);
            Assert.Equal("https://github.com/o/r/actions/runs/123", supervisor.State.CurrentJob!.RunUrl);
            tail.Publish(new StepStartedSignal(null, 1, "test"));
            DateTimeOffset? started = supervisor.State.LastOutputAt;
            Assert.NotNull(started);
            tail.Publish(new StepOutputSignal(null, LogSeverity.Info, "visible secret-value"));
            await UntilAsync(() => supervisor.State.LastOutputAt > started);
            tail.Publish(new StepOutputSignal(null, LogSeverity.Error, "##[error] failure"));
            child.Publish("Job build completed with result: Failed");
            await UntilAsync(() => supervisor.State.LastJob?.Result == JobResult.Failed);
            tail.Publish(new StepCompletedSignal(null, 1, "test", StepStatus.Failed));
            tail.Publish(new StepOutputSignal(null, LogSeverity.Warning, "::add-mask::secret-value"));
            await UntilAsync(() => supervisor.State.LastJob?.LogExcerpt?.Contains("::add-mask::***", StringComparison.Ordinal) == true);
            redactor.Redact("::add-mask::other-job-one");
            redactor.Redact("::add-mask::other-job-two");
            Assert.Equal("secret-value", redactor.Redact("secret-value"));
            tail.Publish(new StepOutputSignal(null, LogSeverity.Warning, "late warning"));
            await UntilAsync(async () => (await services.History.QueryAsync(new() { IncludeExcerpt = true }, TestContext.Current.CancellationToken)).SingleOrDefault()?.LogExcerpt?.Contains("late warning", StringComparison.Ordinal) == true);
            JobExecution saved = Assert.Single(await services.History.QueryAsync(new() { IncludeExcerpt = true }, TestContext.Current.CancellationToken));
            Assert.Equal("test", saved.FailingStep);
            Assert.Equal("https://github.com/o/r/actions/runs/123", saved.RunUrl);
            Assert.Contains("visible ***", saved.LogExcerpt);
            Assert.Contains("##[error] failure", saved.LogExcerpt);
            Assert.DoesNotContain("secret-value", saved.LogExcerpt);
            // The full log has everything, also what came after the result, while its job is still the last one.
            string[] full = [.. (await logs.ReadAsync(saved, TestContext.Current.CancellationToken))!.Select(line => line.Text)];
            Assert.Equal(["visible secret-value", "##[error] failure", "::add-mask::***", "late warning"], full);
            Assert.InRange(saved.LogExcerpt!.Split('\n').Length, 1, JobExecution.MaxExcerptLines);
            Assert.True(System.Text.Encoding.UTF8.GetByteCount(saved.LogExcerpt) <= JobExecution.MaxExcerptBytes);
            await supervisor.StopAsync(StopMode.CancelJobs, TestContext.Current.CancellationToken);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Late_visibility_keeps_late_masks_and_errors(bool nextJobStarted)
    {
        string root = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        try
        {
            var paths = new AppPaths(root);
            var profile = new RunnerProfile { Id = "r", Name = "R", Scope = RunnerScope.Repository, Target = "o/r", InstallDirectory = Path.Combine(root, "r") };
            Directory.CreateDirectory(profile.InstallDirectory);
            var child = new Child(0, ["Running job: build"], hold: true);
            var tail = new ChannelTailer();
            var hooks = new Hooks();
            var github = new GitHub { Visibility = RepositoryVisibility.Public, HoldVisibility = true };
            var services = Services(paths) with { Processes = new Processes(child), GitHub = github, HookEvents = hooks, Tailer = tail };
            await using var supervisor = new RunnerSupervisor(profile, new(), services);
            await supervisor.StartAsync(TestContext.Current.CancellationToken);
            await UntilAsync(() => supervisor.State.CurrentJob is not null);
            Guid id = supervisor.State.CurrentJob!.Id;
            hooks.Publish("o/r", "123");
            await github.VisibilityEntered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            child.Publish("value hunter2-value");
            child.Publish("Job build completed with result: Failed");
            await UntilAsync(() => supervisor.State.LastJob is not null);
            tail.Publish(new StepOutputSignal(null, LogSeverity.Warning, "::add-mask::hunter2-value"));
            tail.Publish(new StepOutputSignal(null, LogSeverity.Error, "late real error"));
            await UntilAsync(() => supervisor.State.LastJob?.LogExcerpt?.Contains("late real error", StringComparison.Ordinal) == true);
            async Task<JobExecution?> Stored() => (await services.History.QueryAsync(new() { IncludeExcerpt = true }, TestContext.Current.CancellationToken)).SingleOrDefault(job => job.Id == id);
            if (nextJobStarted)
            {
                child.Publish("Running job: next");
                await UntilAsync(() => supervisor.State.CurrentJob is not null);
            }
            else await UntilAsync(async () => (await Stored())?.LogExcerpt?.Contains("late real error", StringComparison.Ordinal) == true);
            github.ReleaseVisibility.TrySetResult();
            await UntilAsync(async () => (await Stored())?.Visibility == RepositoryVisibility.Public);
            await supervisor.StopAsync(StopMode.CancelJobs, TestContext.Current.CancellationToken);
            JobExecution saved = (await Stored())!;
            Assert.Equal(RepositoryVisibility.Public, saved.Visibility);
            Assert.Equal(0, saved.Saved!.BillableMinutes);
            Assert.Contains("value ***", saved.LogExcerpt);
            Assert.Contains("late real error", saved.LogExcerpt);
            Assert.DoesNotContain("hunter2", saved.LogExcerpt);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Stop_waits_for_the_last_excerpt_to_be_saved()
    {
        string root = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        try
        {
            var paths = new AppPaths(root);
            var profile = new RunnerProfile { Id = "r", Name = "R", Scope = RunnerScope.Repository, Target = "o/r", InstallDirectory = Path.Combine(root, "r") };
            Directory.CreateDirectory(profile.InstallDirectory);
            var child = new Child(0, ["Running job: build"], hold: true);
            var tail = new ChannelTailer();
            var services = Services(paths) with { Processes = new Processes(child), HookEvents = new Hooks(), Tailer = tail };
            services = services with { History = new SlowHistory(services.History) };
            await using var supervisor = new RunnerSupervisor(profile, new(), services);
            await supervisor.StartAsync(TestContext.Current.CancellationToken);
            await UntilAsync(() => supervisor.State.CurrentJob is not null);
            child.Publish("Job build completed with result: Failed");
            await UntilAsync(() => supervisor.State.LastJob is not null);
            tail.Publish(new StepOutputSignal(null, LogSeverity.Error, "late real error"));
            await UntilAsync(() => supervisor.State.LastJob?.LogExcerpt?.Contains("late real error", StringComparison.Ordinal) == true);
            await supervisor.StopAsync(StopMode.CancelJobs, TestContext.Current.CancellationToken);
            JobExecution saved = Assert.Single(await services.History.QueryAsync(new() { IncludeExcerpt = true }, TestContext.Current.CancellationToken));
            Assert.Contains("late real error", saved.LogExcerpt);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData("Canceled", JobResult.Canceled)]
    [InlineData("Abandoned", JobResult.Abandoned)]
    public async Task Non_success_without_a_known_step_still_persists_an_excerpt(string text, JobResult result)
    {
        string root = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        try
        {
            var paths = new AppPaths(root);
            var profile = new RunnerProfile { Id = "r", Name = "R", Scope = RunnerScope.Repository, Target = "o/r", InstallDirectory = Path.Combine(root, "r") };
            Directory.CreateDirectory(profile.InstallDirectory);
            var child = new Child(0, ["Running job: build"], hold: true);
            var services = Services(paths) with { Processes = new Processes(child) };
            await using var supervisor = new RunnerSupervisor(profile, new(), services);
            await supervisor.StartAsync(TestContext.Current.CancellationToken);
            await UntilAsync(() => supervisor.State.CurrentJob is not null);
            child.Publish("Job build completed with result: " + text);
            child.Finish(0);
            await UntilAsync(() => supervisor.State.LastJob?.Result == result);
            await supervisor.StopAsync(StopMode.CancelJobs, TestContext.Current.CancellationToken);
            JobExecution saved = Assert.Single(await services.History.QueryAsync(new() { IncludeExcerpt = true }, TestContext.Current.CancellationToken));
            Assert.Equal(result, saved.Result);
            Assert.Null(saved.FailingStep);
            Assert.Contains(text, saved.LogExcerpt);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Self_update_uses_root_marker_and_restarts_after_timeout()
    {
        string root = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        try
        {
            var paths = new AppPaths(root);
            var profile = new RunnerProfile { Id = "r", Name = "R", Scope = RunnerScope.Repository, Target = "o/r", InstallDirectory = Path.Combine(root, "r") };
            Directory.CreateDirectory(profile.InstallDirectory);
            var first = new Child(3, ["Runner started"]);
            var second = new Child(7, ["Runner started"], delay: 200);
            var processes = new Processes(first, second);
            var services = Services(paths) with { Processes = processes };
            await using var supervisor = new RunnerSupervisor(profile, new(), services);
            _ = Task.Run(async () => { await Task.Delay(100, TestContext.Current.CancellationToken); File.WriteAllText(Path.Combine(profile.InstallDirectory, "update.finished"), "done"); }, TestContext.Current.CancellationToken);
            await supervisor.StartAsync(TestContext.Current.CancellationToken);
            for (int i = 0; i < 100 && processes.Count < 2; i++) await Task.Delay(20, TestContext.Current.CancellationToken);
            Assert.Equal(2, processes.Count);
            Assert.False(File.Exists(Path.Combine(profile.InstallDirectory, "update.finished")));
            for (int i = 0; i < 100 && supervisor.State.Status != RunnerStatus.Faulted; i++) await Task.Delay(20, TestContext.Current.CancellationToken);
            Assert.Equal(RunnerStatus.Faulted, supervisor.State.Status);
            Assert.DoesNotContain("30 seconds", supervisor.State.Message ?? "");
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Self_update_timeout_restarts_instead_of_faulting()
    {
        string root = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        try
        {
            var paths = new AppPaths(root);
            var profile = new RunnerProfile { Id = "r", Name = "R", Scope = RunnerScope.Repository, Target = "o/r", InstallDirectory = Path.Combine(root, "r") };
            Directory.CreateDirectory(profile.InstallDirectory);
            var processes = new Processes(new Child(3, []), new Child(7, []));
            var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider();
            await using var supervisor = new RunnerSupervisor(profile, new(), Services(paths) with { Processes = processes, Time = time });
            await supervisor.StartAsync(TestContext.Current.CancellationToken);
            for (int i = 0; i < 100 && supervisor.State.Status != RunnerStatus.Updating; i++) await Task.Delay(10, TestContext.Current.CancellationToken);
            Assert.Equal(RunnerStatus.Updating, supervisor.State.Status);
            await Task.Delay(50, TestContext.Current.CancellationToken);
            for (int i = 0; i < 32; i++)
            {
                time.Advance(TimeSpan.FromSeconds(1));
                await Task.Delay(10, TestContext.Current.CancellationToken);
            }
            for (int i = 0; i < 100 && processes.Count < 2; i++) await Task.Delay(10, TestContext.Current.CancellationToken);
            Assert.Equal(2, processes.Count);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Busy_restart_restarts_listener_and_stop_clears_restart()
    {
        string root = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        try
        {
            var paths = new AppPaths(root);
            var profile = new RunnerProfile { Id = "r", Name = "R", Scope = RunnerScope.Repository, Target = "o/r", InstallDirectory = Path.Combine(root, "r") };
            Directory.CreateDirectory(profile.InstallDirectory);
            var first = new Child(0, ["Running job: build"], hold: true);
            var second = new Child(7, ["Listening for Jobs"], hold: true);
            var processes = new Processes(first, second);
            await using var supervisor = new RunnerSupervisor(profile, new(), Services(paths) with { Processes = processes });
            await supervisor.StartAsync(TestContext.Current.CancellationToken);
            for (int i = 0; i < 100 && supervisor.State.Status != RunnerStatus.Busy; i++) await Task.Delay(10, TestContext.Current.CancellationToken);
            await supervisor.RestartAsync(TestContext.Current.CancellationToken);
            Assert.Equal(RunnerStatus.Draining, supervisor.State.Status);
            first.Publish("Job build completed with result: Succeeded");
            first.Finish(0);
            for (int i = 0; i < 100 && processes.Count < 2; i++) await Task.Delay(20, TestContext.Current.CancellationToken);
            Assert.Equal(2, processes.Count);
            await supervisor.StopAsync(StopMode.CancelJobs, TestContext.Current.CancellationToken);
            Assert.Equal(RunnerStatus.Stopped, supervisor.State.Status);
            Assert.Equal(2, processes.Count);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Stop_after_listener_fault_transitions_to_stopped()
    {
        string root = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        try
        {
            var paths = new AppPaths(root);
            var profile = new RunnerProfile { Id = "r", Name = "R", Scope = RunnerScope.Repository, Target = "o/r", InstallDirectory = Path.Combine(root, "r") };
            Directory.CreateDirectory(profile.InstallDirectory);
            var child = new Child(7, ["Listening for Jobs"]);
            await using var supervisor = new RunnerSupervisor(profile, new(), Services(paths) with { Processes = new Processes(child) });
            await supervisor.StartAsync(TestContext.Current.CancellationToken);
            await child.Completion.WaitAsync(TestContext.Current.CancellationToken);
            for (int i = 0; i < 100 && supervisor.State.Status != RunnerStatus.Faulted; i++) await Task.Delay(10, TestContext.Current.CancellationToken);
            Assert.Equal(RunnerStatus.Faulted, supervisor.State.Status);
            await supervisor.StopAsync(StopMode.CancelJobs, TestContext.Current.CancellationToken);
            Assert.Equal(RunnerStatus.Stopped, supervisor.State.Status);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Stop_between_listener_exit_and_backoff_cancels_the_delay_without_starting_another_listener()
    {
        string root = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        try
        {
            var paths = new AppPaths(root);
            var profile = new RunnerProfile { Id = "r", Name = "R", Scope = RunnerScope.Repository, Target = "o/r", InstallDirectory = Path.Combine(root, "r") };
            Directory.CreateDirectory(profile.InstallDirectory);
            var child = new Child(0, ["Listening for Jobs"], hold: true);
            var processes = new Processes(child);
            var time = new BlockingTime();
            await using var supervisor = new RunnerSupervisor(profile, new(), Services(paths) with { Processes = processes, Time = time });
            await supervisor.StartAsync(TestContext.Current.CancellationToken);
            await child.Reading.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            for (int i = 0; i < 100 && supervisor.State.Status != RunnerStatus.Listening; i++) await Task.Delay(10, TestContext.Current.CancellationToken);
            Assert.Equal(RunnerStatus.Listening, supervisor.State.Status);
            time.Arm();
            child.Finish(0);
            await time.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            Task stop = supervisor.StopAsync(StopMode.Drain, TestContext.Current.CancellationToken);
            Assert.False(stop.IsCompleted);
            time.Release.TrySetResult();
            await stop.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            Assert.Equal(RunnerStatus.Stopped, supervisor.State.Status);
            Assert.Equal(1, processes.Count);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Drain_with_a_running_job_waits_and_does_not_interrupt_listener()
    {
        string root = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        try
        {
            var paths = new AppPaths(root);
            var profile = new RunnerProfile { Id = "r", Name = "R", Scope = RunnerScope.Repository, Target = "o/r", InstallDirectory = Path.Combine(root, "r") };
            Directory.CreateDirectory(profile.InstallDirectory);
            var child = new Child(0, ["Running job: build"], hold: true);
            await using var supervisor = new RunnerSupervisor(profile, new(), Services(paths) with { Processes = new Processes(child) });
            await supervisor.StartAsync(TestContext.Current.CancellationToken);
            for (int i = 0; i < 100 && supervisor.State.Status != RunnerStatus.Busy; i++) await Task.Delay(10, TestContext.Current.CancellationToken);
            Assert.Equal(RunnerStatus.Busy, supervisor.State.Status);
            Task stop = supervisor.StopAsync(StopMode.Drain, TestContext.Current.CancellationToken);
            Assert.Equal(RunnerStatus.Draining, supervisor.State.Status);
            Assert.False(stop.IsCompleted);
            Assert.Equal(0, child.Interrupts);
            child.Publish("Job build completed with result: Succeeded");
            child.Finish(0);
            await stop.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            Assert.Equal(JobResult.Succeeded, supervisor.State.LastJob!.Result);
            Assert.Equal(RunnerStatus.Stopped, supervisor.State.Status);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Repeated_disposal_and_stop_after_shutdown_do_not_cancel_a_disposed_lifetime()
    {
        string root = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        try
        {
            var paths = new AppPaths(root);
            var profile = new RunnerProfile { Id = "r", Name = "R", Scope = RunnerScope.Repository, Target = "o/r", InstallDirectory = Path.Combine(root, "r") };
            Directory.CreateDirectory(profile.InstallDirectory);
            var child = new Child(0, [], hold: true);
            var supervisor = new RunnerSupervisor(profile, new(), Services(paths) with { Processes = new Processes(child) });
            await supervisor.StartAsync(TestContext.Current.CancellationToken);
            await child.Reading.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            await supervisor.StopAsync(StopMode.CancelJobs, TestContext.Current.CancellationToken);
            await supervisor.DisposeAsync();
            await supervisor.StopAsync(StopMode.Drain, TestContext.Current.CancellationToken);
            await supervisor.DisposeAsync();
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Stop_immediately_after_start_waits_for_the_loop_and_does_not_register_ephemeral_runner()
    {
        string root = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        try
        {
            var paths = new AppPaths(root);
            var profile = new RunnerProfile { Id = "r", Name = "R", Scope = RunnerScope.Repository, Target = "o/r", InstallDirectory = Path.Combine(root, "r"), Ephemeral = true };
            Directory.CreateDirectory(profile.InstallDirectory);
            var processes = new Processes();
            var registrar = new Registrar();
            var github = new GitHub();
            var services = Services(paths) with { Processes = processes, Registrar = registrar, GitHub = github };
            await using var supervisor = new RunnerSupervisor(profile, new(), services);
            // Keep the queued loop from observing stopping until after StopAsync returns its task.
            object gate = typeof(RunnerSupervisor).GetField("gate", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(supervisor)!;
            Task stop;
            lock (gate)
            {
                Assert.True(supervisor.StartAsync(TestContext.Current.CancellationToken).IsCompletedSuccessfully);
                Assert.Equal(RunnerStatus.Stopped, supervisor.State.Status);
                stop = supervisor.StopAsync(StopMode.CancelJobs, TestContext.Current.CancellationToken);
                Assert.False(stop.IsCompleted);
            }
            await stop.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            Assert.Equal(RunnerStatus.Stopped, supervisor.State.Status);
            Assert.False(registrar.Registered);
            Assert.Equal(0, processes.Count);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Public_repository_visibility_is_cached_and_saved_with_zero_minutes()
    {
        string root = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        try
        {
            var paths = new AppPaths(root);
            var profile = new RunnerProfile { Id = "r", Name = "R", Scope = RunnerScope.Repository, Target = "o/r", InstallDirectory = Path.Combine(root, "r") };
            Directory.CreateDirectory(profile.InstallDirectory);
            var first = new Child(0, ["Running job: build"], hold: true);
            var second = new Child(0, ["Running job: build"], hold: true);
            var github = new GitHub { Visibility = RepositoryVisibility.Public };
            var hooks = new Hooks();
            var services = Services(paths) with { Processes = new Processes(first, second), GitHub = github, HookEvents = hooks };
            await using var supervisor = new RunnerSupervisor(profile, new(), services);
            await supervisor.StartAsync(TestContext.Current.CancellationToken);
            await hooks.Subscribed.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            hooks.Publish("o/r");
            await github.VisibilityEntered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            await UntilAsync(() => supervisor.State.CurrentJob?.Visibility == RepositoryVisibility.Public);
            first.Publish("Job build completed with result: Succeeded");
            first.Finish(0);
            await UntilAsync(() => supervisor.State.LastJob?.Repository == "o/r");
            await supervisor.StopAsync(StopMode.CancelJobs, TestContext.Current.CancellationToken);
            JobExecution history = Assert.Single(await services.History.QueryAsync(new(), TestContext.Current.CancellationToken));
            Assert.Equal(RepositoryVisibility.Public, history.Visibility);
            Assert.Equal(new MinutesEstimate(0, 0) { Dollars = 0 }, history.Saved);

            await supervisor.StartAsync(TestContext.Current.CancellationToken);
            await UntilAsync(() => supervisor.State.CurrentJob?.JobName == "build");
            hooks.Publish("O/R");
            await UntilAsync(() => supervisor.State.CurrentJob?.Visibility == RepositoryVisibility.Public);
            second.Publish("Job build completed with result: Succeeded");
            second.Finish(0);
            await UntilAsync(() => supervisor.State.LastJob?.Visibility == RepositoryVisibility.Public);
            await supervisor.StopAsync(StopMode.CancelJobs, TestContext.Current.CancellationToken);
            Assert.Equal(1, github.VisibilityCalls);
            Assert.Equal(2, (await services.History.QueryAsync(new(), TestContext.Current.CancellationToken)).Count);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Slow_visibility_does_not_delay_history_and_late_public_result_updates_it()
    {
        string root = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        try
        {
            var paths = new AppPaths(root);
            var profile = new RunnerProfile { Id = "r", Name = "R", Scope = RunnerScope.Repository, Target = "o/r", InstallDirectory = Path.Combine(root, "r") };
            Directory.CreateDirectory(profile.InstallDirectory);
            var child = new Child(0, ["Running job: build"], hold: true);
            var github = new GitHub { Visibility = RepositoryVisibility.Public, HoldVisibility = true };
            var hooks = new Hooks();
            var services = Services(paths) with { Processes = new Processes(child), GitHub = github, HookEvents = hooks };
            await using var supervisor = new RunnerSupervisor(profile, new(), services);
            await supervisor.StartAsync(TestContext.Current.CancellationToken);
            await hooks.Subscribed.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            hooks.Publish("o/r");
            await github.VisibilityEntered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            child.Publish("Job build completed with result: Succeeded");
            child.Finish(0);
            await UntilAsync(() => supervisor.State.LastJob is not null);
            await supervisor.StopAsync(StopMode.CancelJobs, TestContext.Current.CancellationToken);
            JobExecution history = Assert.Single(await services.History.QueryAsync(new(), TestContext.Current.CancellationToken));
            Assert.Equal(RepositoryVisibility.Unknown, history.Visibility);
            Assert.True(history.Saved!.BillableMinutes > 0);
            github.ReleaseVisibility.TrySetResult();
            await UntilAsync(async () =>
            {
                var saved = Assert.Single(await services.History.QueryAsync(new(), TestContext.Current.CancellationToken));
                return saved.Visibility == RepositoryVisibility.Public && saved.Saved?.BillableMinutes == 0;
            });
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Failed_visibility_falls_back_to_unknown_and_does_not_lose_history()
    {
        string root = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        try
        {
            var paths = new AppPaths(root);
            var profile = new RunnerProfile { Id = "r", Name = "R", Scope = RunnerScope.Repository, Target = "o/r", InstallDirectory = Path.Combine(root, "r") };
            Directory.CreateDirectory(profile.InstallDirectory);
            var child = new Child(0, ["Running job: build"], hold: true);
            var github = new GitHub { VisibilityFailure = true };
            var hooks = new Hooks();
            var services = Services(paths) with { Processes = new Processes(child), GitHub = github, HookEvents = hooks };
            await using var supervisor = new RunnerSupervisor(profile, new(), services);
            await supervisor.StartAsync(TestContext.Current.CancellationToken);
            await hooks.Subscribed.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            hooks.Publish("o/r");
            await github.VisibilityEntered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            child.Publish("Job build completed with result: Succeeded");
            child.Finish(0);
            await UntilAsync(() => supervisor.State.LastJob is not null);
            await supervisor.StopAsync(StopMode.CancelJobs, TestContext.Current.CancellationToken);
            JobExecution history = Assert.Single(await services.History.QueryAsync(new(), TestContext.Current.CancellationToken));
            Assert.Equal(RepositoryVisibility.Unknown, history.Visibility);
            Assert.True(history.Saved!.BillableMinutes > 0);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Visibility_cache_expires_and_hung_lookups_return_unknown()
    {
        string root = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        try
        {
            var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider();
            var github = new GitHub { Visibility = RepositoryVisibility.Public };
            var services = Services(new AppPaths(root)) with { Time = time, GitHub = github };
            Assert.Equal(RepositoryVisibility.Public, await services.GetRepositoryVisibilityAsync("o/r", "https://github.com"));
            github.Visibility = RepositoryVisibility.Private;
            Assert.Equal(RepositoryVisibility.Public, await services.GetRepositoryVisibilityAsync("O/R", "https://github.com/"));
            time.Advance(TimeSpan.FromMinutes(5));
            Assert.Equal(RepositoryVisibility.Private, await services.GetRepositoryVisibilityAsync("O/R", "https://github.com"));
            Assert.Equal(2, github.VisibilityCalls);

            var hung = new GitHub { HoldVisibility = true };
            services = services with { GitHub = hung };
            Task<RepositoryVisibility> lookup = services.GetRepositoryVisibilityAsync("o/hung", "https://github.com");
            await hung.VisibilityEntered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            time.Advance(TimeSpan.FromSeconds(5));
            Assert.Equal(RepositoryVisibility.Unknown, await lookup.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
            hung.ReleaseVisibility.TrySetResult();
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Unknown_visibility_retries_and_updates_the_same_completed_run()
    {
        string root = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        try
        {
            var paths = new AppPaths(root);
            var profile = new RunnerProfile { Id = "r", Name = "R", Scope = RunnerScope.Repository, Target = "o/r", InstallDirectory = Path.Combine(root, "r") };
            Directory.CreateDirectory(profile.InstallDirectory);
            var child = new Child(0, ["Running job: build"], hold: true);
            var github = new GitHub { VisibilityByCall = call => call == 1 ? RepositoryVisibility.Unknown : RepositoryVisibility.Public };
            var hooks = new Hooks();
            var services = Services(paths) with { Processes = new Processes(child), GitHub = github, HookEvents = hooks };
            await using var supervisor = new RunnerSupervisor(profile, new(), services);
            await supervisor.StartAsync(TestContext.Current.CancellationToken);
            await hooks.Subscribed.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            hooks.Publish("o/r", "123");
            await github.VisibilityEntered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            child.Publish("Job build completed with result: Succeeded");
            child.Finish(0);
            await UntilAsync(() => supervisor.State.LastJob is not null);
            await UntilAsync(async () =>
            {
                var saved = Assert.Single(await services.History.QueryAsync(new(), TestContext.Current.CancellationToken));
                return saved.Visibility == RepositoryVisibility.Public && saved.Saved?.BillableMinutes == 0;
            });
            Assert.Equal(2, github.VisibilityCalls);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Only_first_job_started_hook_updates_a_completed_job()
    {
        string root = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        try
        {
            var paths = new AppPaths(root);
            var profile = new RunnerProfile { Id = "r", Name = "R", Scope = RunnerScope.Repository, Target = "o/r", InstallDirectory = Path.Combine(root, "r") };
            Directory.CreateDirectory(profile.InstallDirectory);
            var child = new Child(0, ["Running job: build"], hold: true);
            var hooks = new Hooks();
            var services = Services(paths) with { Processes = new Processes(child), GitHub = new GitHub(), HookEvents = hooks };
            await using var supervisor = new RunnerSupervisor(profile, new(), services);
            await supervisor.StartAsync(TestContext.Current.CancellationToken);
            await hooks.Subscribed.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            child.Publish("Job build completed with result: Succeeded");
            await UntilAsync(() => supervisor.State.LastJob is not null);
            hooks.Publish("o/first", "123");
            await UntilAsync(() => supervisor.State.LastJob?.RunId == 123);
            hooks.Publish("o/second", "456");
            await UntilAsync(() => hooks.Consumed >= 2);
            Assert.Equal("o/first", supervisor.State.LastJob!.Repository);
            Assert.Equal(123, supervisor.State.LastJob.RunId);
            await supervisor.StopAsync(StopMode.CancelJobs, TestContext.Current.CancellationToken);
            Assert.Equal("o/first", Assert.Single(await services.History.QueryAsync(new(), TestContext.Current.CancellationToken)).Repository);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Stale_hook_does_not_claim_job_before_current_event_and_duplicate()
    {
        string root = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        try
        {
            var paths = new AppPaths(root);
            var profile = new RunnerProfile { Id = "r", Name = "R", Scope = RunnerScope.Repository, Target = "o/r", InstallDirectory = Path.Combine(root, "r") };
            Directory.CreateDirectory(profile.InstallDirectory);
            var child = new Child(0, ["Running job: build"], hold: true);
            var hooks = new Hooks();
            var github = new GitHub { VisibilityByRepository = repository => repository == "o/current" ? RepositoryVisibility.Public : RepositoryVisibility.Private };
            var services = Services(paths) with { Processes = new Processes(child), GitHub = github, HookEvents = hooks };
            await using var supervisor = new RunnerSupervisor(profile, new(), services);
            await supervisor.StartAsync(TestContext.Current.CancellationToken);
            await hooks.Subscribed.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            DateTimeOffset started = supervisor.State.CurrentJob!.StartedAt;

            hooks.Publish("o/stale", "111", started.AddSeconds(-6));
            await UntilAsync(() => hooks.Consumed >= 1);
            Assert.Null(supervisor.State.CurrentJob?.Repository);
            Assert.Equal(0, github.VisibilityCalls);
            hooks.Publish("o/current", "222", started.AddSeconds(-2));
            await UntilAsync(() => supervisor.State.CurrentJob is { RunId: 222, Visibility: RepositoryVisibility.Public });
            hooks.Publish("o/duplicate", "333", started.AddSeconds(1));
            await UntilAsync(() => hooks.Consumed >= 3);
            child.Publish("Job build completed with result: Succeeded");
            await UntilAsync(() => supervisor.State.LastJob is not null);

            var completed = Assert.IsType<JobExecution>(supervisor.State.LastJob);
            Assert.Equal("o/current", completed.Repository);
            Assert.Equal(222, completed.RunId);
            Assert.Equal(RepositoryVisibility.Public, completed.Visibility);
            Assert.Equal(["o/current"], github.VisibilityRepositories);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Job_started_hook_arriving_after_completion_updates_history()
    {
        string root = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        try
        {
            var paths = new AppPaths(root);
            var profile = new RunnerProfile { Id = "r", Name = "R", Scope = RunnerScope.Repository, Target = "o/r", InstallDirectory = Path.Combine(root, "r") };
            Directory.CreateDirectory(profile.InstallDirectory);
            var child = new Child(0, ["Running job: build"], hold: true);
            var github = new GitHub { Visibility = RepositoryVisibility.Public };
            var hooks = new Hooks();
            var services = Services(paths) with { Processes = new Processes(child), GitHub = github, HookEvents = hooks };
            await using var supervisor = new RunnerSupervisor(profile, new(), services);
            await supervisor.StartAsync(TestContext.Current.CancellationToken);
            await hooks.Subscribed.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            child.Publish("Job build completed with result: Succeeded");
            await UntilAsync(() => supervisor.State.LastJob is not null);
            hooks.Publish("o/r");
            await UntilAsync(async () =>
            {
                var saved = Assert.Single(await services.History.QueryAsync(new(), TestContext.Current.CancellationToken));
                return saved.Repository == "o/r" && saved.Visibility == RepositoryVisibility.Public && saved.Saved?.BillableMinutes == 0;
            });
            Assert.Equal("o/r", supervisor.State.LastJob!.Repository);
            await supervisor.StopAsync(StopMode.CancelJobs, TestContext.Current.CancellationToken);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    internal static async Task UntilAsync(Func<bool> condition)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!condition()) await Task.Delay(10, deadline.Token);
    }

    private static async Task UntilAsync(Func<Task<bool>> condition)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!await condition()) await Task.Delay(10, deadline.Token);
    }

    [Fact]
    public async Task Ephemeral_unregistered_and_mid_job_crash_are_handled()
    {
        string root = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        try
        {
            var paths = new AppPaths(root);
            var profile = new RunnerProfile { Id = "r", Name = "R", Scope = RunnerScope.Repository, Target = "o/r", InstallDirectory = Path.Combine(root, "r"), Ephemeral = true };
            Directory.CreateDirectory(profile.InstallDirectory);
            var child = new Child(42, ["Running job: build"], hold: true);
            var registrar = new Registrar();
            var github = new GitHub();
            var services = Services(paths) with { Processes = new Processes(child), Registrar = registrar, GitHub = github };
            await using var supervisor = new RunnerSupervisor(profile, new(), services);
            await supervisor.StartAsync(TestContext.Current.CancellationToken);
            for (int i = 0; i < 100 && supervisor.State.Status != RunnerStatus.Busy; i++) await Task.Delay(10, TestContext.Current.CancellationToken);
            Assert.True(registrar.Registered);
            child.Finish(42);
            for (int i = 0; i < 100 && supervisor.State.Status != RunnerStatus.BackingOff; i++) await Task.Delay(10, TestContext.Current.CancellationToken);
            Assert.Equal(JobResult.Unknown, supervisor.State.LastJob!.Result);
            Assert.Equal(JobResult.Unknown, Assert.Single(await services.History.QueryAsync(new(), TestContext.Current.CancellationToken)).Result);
            await supervisor.StopAsync(StopMode.Drain, TestContext.Current.CancellationToken);
            Assert.Equal(RunnerStatus.Stopped, supervisor.State.Status);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Ephemeral_exit_without_a_job_stops_and_releases_the_runner_lock()
    {
        string root = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        try
        {
            var paths = new AppPaths(root);
            var profile = new RunnerProfile { Id = "r", Name = "R", Scope = RunnerScope.Repository, Target = "o/r", InstallDirectory = Path.Combine(root, "r"), Ephemeral = true };
            Directory.CreateDirectory(profile.InstallDirectory);
            var registrar = new Registrar();
            await registrar.RegisterAsync(profile, new SecretValue("token"), false, TestContext.Current.CancellationToken);
            var child = new Child(0, ["Listening for Jobs"]);
            var services = Services(paths) with { Processes = new Processes(child), Registrar = registrar };
            await using var supervisor = new RunnerSupervisor(profile, new(), services);
            await supervisor.StartAsync(TestContext.Current.CancellationToken);
            await child.Completion.WaitAsync(TestContext.Current.CancellationToken);
            for (int i = 0; i < 100; i++)
            {
                using IDisposable? lease = services.Lock.TryAcquireRunner(profile);
                if (lease is not null) break;
                await Task.Delay(10, TestContext.Current.CancellationToken);
            }
            Assert.Equal(RunnerStatus.Stopped, supervisor.State.Status);
            using IDisposable? available = services.Lock.TryAcquireRunner(profile);
            Assert.NotNull(available);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Stop_during_recycling_cancels_registration_and_does_not_start_listener()
    {
        string root = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        try
        {
            var paths = new AppPaths(root);
            var profile = new RunnerProfile { Id = "r", Name = "R", Scope = RunnerScope.Repository, Target = "o/r", InstallDirectory = Path.Combine(root, "r"), Ephemeral = true };
            Directory.CreateDirectory(profile.InstallDirectory);
            var github = new GitHub { Wait = true };
            var processes = new Processes();
            await using var supervisor = new RunnerSupervisor(profile, new(), Services(paths) with { Processes = processes, GitHub = github, Registrar = new Registrar() });
            await supervisor.StartAsync(TestContext.Current.CancellationToken);
            for (int i = 0; i < 100 && !github.Entered; i++) await Task.Delay(10, TestContext.Current.CancellationToken);
            Assert.True(github.Entered);
            await supervisor.StopAsync(StopMode.Drain, TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
            Assert.Equal(RunnerStatus.Stopped, supervisor.State.Status);
            Assert.Null(processes.Spec);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Worker_result_is_saved_when_listener_crashes_mid_job()
    {
        string root = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        try
        {
            var paths = new AppPaths(root);
            var profile = new RunnerProfile { Id = "r", Name = "R", Scope = RunnerScope.Repository, Target = "o/r", InstallDirectory = Path.Combine(root, "r") };
            Directory.CreateDirectory(profile.InstallDirectory);
            var child = new Child(42, ["Running job: build"], hold: true);
            var services = Services(paths) with { Processes = new Processes(child), Tailer = new Tailer() };
            await using var supervisor = new RunnerSupervisor(profile, new(), services);
            await supervisor.StartAsync(TestContext.Current.CancellationToken);
            for (int i = 0; i < 100 && supervisor.State.Status != RunnerStatus.Busy; i++) await Task.Delay(10, TestContext.Current.CancellationToken);
            await Task.Delay(50, TestContext.Current.CancellationToken);
            child.Finish(42);
            for (int i = 0; i < 100 && supervisor.State.Status != RunnerStatus.BackingOff; i++) await Task.Delay(10, TestContext.Current.CancellationToken);
            Assert.Equal(JobResult.Failed, supervisor.State.LastJob!.Result);
            Assert.Equal(JobResult.Failed, Assert.Single(await services.History.QueryAsync(new(), TestContext.Current.CancellationToken)).Result);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Real_fake_listener_restarts_after_busy_job_and_saves_mid_job_crash()
        {
            string root = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
            try
            {
                var paths = new AppPaths(root);
                var profile = new RunnerProfile { Id = "r", Name = "R", Scope = RunnerScope.Repository, Target = "o/r", InstallDirectory = Path.Combine(root, "r") };
                Directory.CreateDirectory(profile.InstallDirectory);
                string finish = Path.Combine(root, "finish");
                var processes = new ListenerProcesses(
                    ["--scenario", "success", "--hold", "--finish-file", finish],
                    ["--scenario", "idle"]);
                await using (var supervisor = new RunnerSupervisor(profile, new(), Services(paths) with { Processes = processes }))
                {
                    await supervisor.StartAsync(TestContext.Current.CancellationToken);
                    for (int i = 0; i < 150 && supervisor.State.Status != RunnerStatus.Busy; i++) await Task.Delay(20, TestContext.Current.CancellationToken);
                    Assert.Equal(RunnerStatus.Busy, supervisor.State.Status);
                    await supervisor.RestartAsync(TestContext.Current.CancellationToken);
                    File.WriteAllText(finish, "done");
                    for (int i = 0; i < 150 && processes.Count < 2; i++) await Task.Delay(20, TestContext.Current.CancellationToken);
                    Assert.Equal(2, processes.Count);
                    await supervisor.StopAsync(StopMode.CancelJobs, TestContext.Current.CancellationToken);
                }
                var crash = new ListenerProcesses(["--scenario", "crash"]);
                await using (var supervisor = new RunnerSupervisor(profile, new(), Services(paths) with { Processes = crash }))
                {
                    await supervisor.StartAsync(TestContext.Current.CancellationToken);
                    for (int i = 0; i < 150 && supervisor.State.Status != RunnerStatus.BackingOff; i++) await Task.Delay(20, TestContext.Current.CancellationToken);
                    Assert.Equal(JobResult.Unknown, supervisor.State.LastJob!.Result);
                    await supervisor.StopAsync(StopMode.Drain, TestContext.Current.CancellationToken);
                }
            }
            finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
        }

    [Fact]
    public async Task Real_fake_listener_self_update_restarts_when_root_marker_appears()
        {
            string root = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
            try
            {
                var paths = new AppPaths(root);
                var profile = new RunnerProfile { Id = "r", Name = "R", Scope = RunnerScope.Repository, Target = "o/r", InstallDirectory = Path.Combine(root, "r") };
                Directory.CreateDirectory(profile.InstallDirectory);
                var processes = new ListenerProcesses(["--scenario", "update"], ["--scenario", "idle"]);
                await using var supervisor = new RunnerSupervisor(profile, new(), Services(paths) with { Processes = processes });
                await supervisor.StartAsync(TestContext.Current.CancellationToken);
                for (int i = 0; i < 150 && supervisor.State.Status != RunnerStatus.Updating; i++) await Task.Delay(20, TestContext.Current.CancellationToken);
                Assert.Equal(RunnerStatus.Updating, supervisor.State.Status);
                File.WriteAllText(Path.Combine(profile.InstallDirectory, "update.finished"), "done");
                for (int i = 0; i < 150 && processes.Count < 2; i++) await Task.Delay(20, TestContext.Current.CancellationToken);
                Assert.Equal(2, processes.Count);
                await supervisor.StopAsync(StopMode.CancelJobs, TestContext.Current.CancellationToken);
            }
            finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
        }
    internal static SupervisorServices Services(IAppPaths paths)
    {
        var redactor = new SecretRedactor();
        return new(Fake<IProcessRunner>(), new DiagnosticsParser(), new DiagnosticsTailer(new DiagnosticsParser(), TimeProvider.System), new HookEventReader(paths, TimeProvider.System),
            Fake<IRunnerRegistrar>(), Fake<IGitHubClient>(), new SqliteRunHistoryStore(paths), new MinutesEstimator(), new LogHub(redactor, TimeProvider.System), redactor, new SupervisorLock(paths, Path.Combine(paths.DataDirectory, "locks")), paths, TimeProvider.System);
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
                new MinutesEstimator(), new LogHub(redactor, TimeProvider.System), redactor, new SupervisorLock(paths, Path.Combine(paths.DataDirectory, "locks")), paths, TimeProvider.System);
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
            Assert.True(processes.Spec.Environment.ContainsKey("GH_CONFIG_DIR"));
            Assert.Null(processes.Spec.Environment["GH_CONFIG_DIR"]);
            Assert.True(processes.Spec.Environment.ContainsKey("BUILDPANE_SERVICE"));
            Assert.Null(processes.Spec.Environment["BUILDPANE_SERVICE"]);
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
                    new MinutesEstimator(), new LogHub(redactor, TimeProvider.System), redactor, new SupervisorLock(paths, Path.Combine(paths.DataDirectory, "locks")), paths, TimeProvider.System);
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

    internal sealed class Processes(params Child[] children) : IProcessRunner
    {
        public ProcessSpec? Spec { get; private set; }
        public Child Process => children.Length == 0 ? defaultChild.Value : children[0];
        private readonly Lazy<Child> defaultChild = new(() => new(7, ["Runner started"]));
        private int count;
        public int Count => Volatile.Read(ref count);
        public Task<ProcessResult> RunAsync(ProcessSpec spec, TimeSpan timeout, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IManagedProcess Start(ProcessSpec spec) { Spec = spec; return children.Length == 0 ? Process : children[Math.Min(Interlocked.Increment(ref count) - 1, children.Length - 1)]; }
        public int StartDetached(ProcessSpec spec) => throw new NotSupportedException();
    }

    internal sealed class Child(int code, string[] lines, Action<string>? observe = null, bool hold = false, int delay = 0) : IManagedProcess
    {
        private readonly TaskCompletionSource<int> exit = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Channel<ProcessOutputLine> output = Channel.CreateUnbounded<ProcessOutputLine>();
        private int interrupts;
        internal TaskCompletionSource Reading { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Interrupts => Volatile.Read(ref interrupts);
        public int Id => Environment.ProcessId;
        public Task<int> Completion => exit.Task;
        public void Publish(string line) => output.Writer.TryWrite(new(line, false));
        public void Finish(int value) { exit.TrySetResult(value); output.Writer.TryComplete(); }
        public async IAsyncEnumerable<ProcessOutputLine> ReadOutputAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Reading.TrySetResult();
            foreach (string line in lines) { observe?.Invoke(line); yield return new(line, line.Contains("no longer exists", StringComparison.Ordinal)); }
            if (delay > 0) await Task.Delay(delay, cancellationToken);
            if (!hold) { exit.TrySetResult(code); yield break; }
            await foreach (var line in output.Reader.ReadAllAsync(cancellationToken)) yield return line;
        }
        internal bool IgnoresInterrupt { get; init; }
        internal bool Killed { get; private set; }
        public bool Interrupt() { Interlocked.Increment(ref interrupts); if (!IgnoresInterrupt) Finish(0); return true; }
        public void KillTree() { Killed = true; if (IgnoresInterrupt) Finish(137); }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class BlockingTime : TimeProvider
    {
        private readonly Microsoft.Extensions.Time.Testing.FakeTimeProvider inner = new();
        private int armed;
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal void Arm() => Volatile.Write(ref armed, 1);
        public override DateTimeOffset GetUtcNow()
        {
            if (Interlocked.Exchange(ref armed, 0) != 0)
            {
                Entered.TrySetResult();
                if (!Release.Task.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("Backoff window was not released.");
            }
            return inner.GetUtcNow();
        }
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) => inner.CreateTimer(callback, state, dueTime, period);
    }

    private sealed class Registrar : IRunnerRegistrar
    {
        public bool Registered { get; private set; }
        internal int Calls { get; private set; }
        internal bool Block { get; init; }
        internal TaskCompletionSource Removing { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource? ReleaseRemoval { get; init; }
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool IsRegistered(RunnerProfile profile) => Registered;
        public async Task RegisterAsync(RunnerProfile profile, SecretValue registrationToken, bool replace, CancellationToken cancellationToken = default)
        {
            Calls++;
            Entered.TrySetResult();
            if (Block) await Release.Task.WaitAsync(cancellationToken);
            if (Registered) throw new BuildPaneException("Cannot configure the runner because it is already configured.");
            Registered = true;
        }
        public Task UnregisterAsync(RunnerProfile profile, SecretValue? removalToken, CancellationToken cancellationToken = default) { Registered = false; Removing.TrySetResult(); return ReleaseRemoval?.Task ?? Task.CompletedTask; }
    }

    private sealed class Tailer : IDiagnosticsTailer
    {
        public async IAsyncEnumerable<RunnerSignal> TailAsync(string runnerDirectory, DateTimeOffset jobStartedAt,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            yield return new WorkerJobResultSignal(null, JobResult.Failed);
            await Task.Delay(Timeout.Infinite, cancellationToken);
        }
    }

    private sealed class HeldTailer : IDiagnosticsTailer
    {
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async IAsyncEnumerable<RunnerSignal> TailAsync(string runnerDirectory, DateTimeOffset jobStartedAt,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Entered.TrySetResult();
            yield return new WorkerJobResultSignal(null, JobResult.Failed);
            await Release.Task;
        }
    }

    private sealed class ListenerProcesses(params string[][] scenarios) : IProcessRunner
    {
        private readonly BuildPane.Runner.Processes.ProcessRunner processes = new();
        internal int Count { get; private set; }
        public Task<ProcessResult> RunAsync(ProcessSpec spec, TimeSpan timeout, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IManagedProcess Start(ProcessSpec spec)
        {
            string fake = Path.Combine(AppContext.BaseDirectory, "BuildPane.FakeListener.dll");
            string runtime = Path.Combine(AppContext.BaseDirectory, "BuildPane.Tests.runtimeconfig.json");
            string[] scenario = scenarios[Math.Min(Count++, scenarios.Length - 1)];
            return processes.Start(new(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet",
                ["exec", "--runtimeconfig", runtime, fake, "run", .. scenario]) { WorkingDirectory = spec.WorkingDirectory });
        }
        public int StartDetached(ProcessSpec spec) => throw new NotSupportedException();
    }

    private sealed class GitHub : IGitHubClient
    {
        public bool Wait { get; init; }
        public bool Entered { get; private set; }
        public RepositoryVisibility Visibility { get; set; } = RepositoryVisibility.Unknown;
        public Func<int, RepositoryVisibility>? VisibilityByCall { get; init; }
        public bool HoldVisibility { get; init; }
        public bool VisibilityFailure { get; init; }
        public Func<string, RepositoryVisibility>? VisibilityByRepository { get; init; }
        public System.Collections.Concurrent.ConcurrentQueue<string> VisibilityRepositories { get; } = new();
        public TaskCompletionSource VisibilityEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseVisibility { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int visibilityCalls;
        public int VisibilityCalls => Volatile.Read(ref visibilityCalls);
        public Task<GitHubCliStatus> GetCliStatusAsync(string gitHubUrl, CancellationToken cancellationToken = default) => Task.FromResult(GitHubCliStatus.Authenticated);
        public async Task<SecretValue> CreateRunnerTokenAsync(RunnerTokenKind kind, RunnerScope scope, string target, string? githubUrl, CancellationToken cancellationToken = default)
        {
            Entered = true;
            if (Wait) await Task.Delay(Timeout.Infinite, cancellationToken);
            return new SecretValue("test");
        }
        public async Task<RepositoryVisibility> GetVisibilityAsync(string target, string? githubUrl, CancellationToken cancellationToken = default)
        {
            int call = Interlocked.Increment(ref visibilityCalls);
            VisibilityRepositories.Enqueue(target);
            VisibilityEntered.TrySetResult();
            if (HoldVisibility) await ReleaseVisibility.Task.WaitAsync(cancellationToken);
            if (VisibilityFailure) throw new IOException("lookup failed");
            return VisibilityByRepository?.Invoke(target) ?? VisibilityByCall?.Invoke(call) ?? Visibility;
        }
    }

    private sealed class Hooks : IHookEventReader
    {
        private readonly Channel<HookEvent> events = Channel.CreateUnbounded<HookEvent>();
        private int consumed;
        internal int Consumed => Volatile.Read(ref consumed);
        internal TaskCompletionSource Subscribed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal void Publish(string repository, string? run = null, DateTimeOffset? timestamp = null) => events.Writer.TryWrite(new() { Kind = HookEventKind.JobStarted, RunnerId = "r", Repository = repository, RunId = run, Timestamp = timestamp ?? DateTimeOffset.UtcNow });
        public async IAsyncEnumerable<HookEvent> ReadAllAsync(string runnerId, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Subscribed.TrySetResult();
            await foreach (HookEvent value in events.Reader.ReadAllAsync(cancellationToken))
            {
                yield return value;
                Interlocked.Increment(ref consumed);
            }
        }
    }

    private sealed class SlowHistory(IRunHistoryStore inner) : IRunHistoryStore
    {
        public async Task SaveAsync(JobExecution job, CancellationToken cancellationToken = default)
        {
            await Task.Delay(300, cancellationToken);
            await inner.SaveAsync(job, cancellationToken);
        }
        public Task<IReadOnlyList<JobExecution>> QueryAsync(RunHistoryQuery query, CancellationToken cancellationToken = default) => inner.QueryAsync(query, cancellationToken);
        public Task<RunHistorySummary> SummarizeAsync(RunHistoryQuery query, CancellationToken cancellationToken = default) => inner.SummarizeAsync(query, cancellationToken);
        public Task<TimeSpan?> AverageDurationAsync(string repository, string workflow, string jobKey, string jobName, CancellationToken cancellationToken = default) => inner.AverageDurationAsync(repository, workflow, jobKey, jobName, cancellationToken);
        public Task<int> PruneAsync(DateTimeOffset olderThan, CancellationToken cancellationToken = default) => inner.PruneAsync(olderThan, cancellationToken);
    }

    private sealed class ChannelTailer : IDiagnosticsTailer
    {
        private readonly Channel<RunnerSignal> signals = Channel.CreateUnbounded<RunnerSignal>();
        internal void Publish(RunnerSignal signal) => signals.Writer.TryWrite(signal);
        public async IAsyncEnumerable<RunnerSignal> TailAsync(string runnerDirectory, DateTimeOffset jobStartedAt, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await foreach (RunnerSignal signal in signals.Reader.ReadAllAsync(cancellationToken)) yield return signal;
        }
    }
}
