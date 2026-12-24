using BuildPane.Core.Abstractions;
using BuildPane.Core.Configuration;
using BuildPane.Core.Models;
using BuildPane.Runner.Provisioning;

namespace BuildPane.Tests.Runner;

public sealed class RunnerCleanerTests
{
    [Fact]
    public async Task Default_age_uses_newest_entry_and_preserves_bookkeeping()
    {
        using var fixture = new Fixture();
        string old = fixture.Folder("repo", "nested");
        string file = Path.Combine(old, "old");
        File.WriteAllText(file, "old");
        Date(old, -8); Date(file, -8); Date(Path.GetDirectoryName(old)!, -8);
        string recent = fixture.Folder("recent", "nested");
        string newFile = Path.Combine(recent, "new");
        File.WriteAllText(newFile, "new"); Date(newFile, -2);
        foreach (string name in new[] { "_tool", "_actions", "_temp", "_PipelineMapping" })
        { string folder = fixture.Folder(name); File.WriteAllText(Path.Combine(folder, "keep"), "keep"); Date(folder, -20); }
        CleanResult result = await fixture.Cleaner.CleanAsync(new(), TestContext.Current.CancellationToken);
        Assert.False(result.HasFailures);
        Assert.Contains(result.Removed, item => item.Path == Path.GetDirectoryName(old));
        Assert.False(Directory.Exists(Path.GetDirectoryName(old)));
        Assert.True(File.Exists(newFile));
        foreach (string name in new[] { "_tool", "_actions", "_temp", "_PipelineMapping" }) Assert.True(Directory.Exists(Path.Combine(fixture.Work, name)));
        Assert.Equal(3, result.ReclaimedBytes);
    }

    [Fact]
    public async Task Dry_run_and_diag_only_do_not_change_work()
    {
        using var fixture = new Fixture();
        string folder = fixture.Folder("repo"); string file = Path.Combine(folder, "old");
        File.WriteAllText(file, "12345"); Date(file, -20); Date(folder, -20);
        CleanResult preview = await fixture.Cleaner.CleanAsync(new(DryRun: true), TestContext.Current.CancellationToken);
        Assert.True(preview.DryRun);
        Assert.Equal(5, preview.ReclaimedBytes);
        Assert.True(File.Exists(file));
        string diag = fixture.Diag("Worker_1.log", -20);
        string current = fixture.Diag("Worker_2.log", -1);
        string listener = fixture.Diag("Runner_1.log", -1);
        string stale = fixture.Diag("Runner_0.log", -20);
        CleanResult diagnostics = await fixture.Cleaner.CleanAsync(new(DiagOnly: true), TestContext.Current.CancellationToken);
        Assert.True(File.Exists(file));
        Assert.False(File.Exists(diag)); Assert.False(File.Exists(stale));
        Assert.True(File.Exists(current)); Assert.True(File.Exists(listener));
        Assert.Contains(diagnostics.Removed, item => item.Path == diag);
    }

    [Fact]
    public async Task Busy_and_supervised_runners_are_skipped_without_modifying_them()
    {
        using var fixture = new Fixture();
        string folder = fixture.Folder("repo"); File.WriteAllText(Path.Combine(folder, "old"), "old");
        fixture.Active = true;
        CleanResult external = await fixture.Cleaner.CleanAsync(new(OlderThanDays: 0), TestContext.Current.CancellationToken);
        Assert.False(external.HasFailures);
        Assert.Contains("outside BuildPane", external.Skipped[0].Reason);
        Assert.True(Directory.Exists(folder));
        fixture.Active = false; fixture.Lock.Available = false;
        CleanResult supervised = await fixture.Cleaner.CleanAsync(new(OlderThanDays: 0), TestContext.Current.CancellationToken);
        Assert.False(supervised.HasFailures);
        Assert.Contains("buildpane stop", supervised.Skipped[0].Reason);
        Assert.True(Directory.Exists(folder));
    }

    [Theory]
    [InlineData(RunnerStatus.Draining, "draining")]
    [InlineData(RunnerStatus.Busy, "busy")]
    [InlineData(RunnerStatus.Listening, "idle")]
    public async Task Daemon_draining_busy_and_idle_runners_are_skipped(RunnerStatus status, string reason)
    {
        using var fixture = new Fixture();
        string folder = fixture.Folder("repo");
        File.WriteAllText(Path.Combine(folder, "keep"), "keep");
        Date(folder, -20);
        fixture.Bridge.State = status;
        fixture.Lock.Available = false;

        CleanResult result = await fixture.Cleaner.CleanAsync(new(OlderThanDays: 0), TestContext.Current.CancellationToken);

        Assert.False(result.HasFailures);
        Assert.Contains(reason, Assert.Single(result.Skipped).Reason);
        Assert.True(Directory.Exists(folder));
    }

    [Fact]
    public async Task Paused_daemon_runner_is_skipped_when_its_runner_lock_is_held()
    {
        using var fixture = new Fixture();
        string folder = fixture.Folder("repo");
        File.WriteAllText(Path.Combine(folder, "old"), "old");
        Date(folder, -20);
        fixture.Bridge.State = RunnerStatus.Paused;
        fixture.Lock.Available = false;

        CleanResult result = await fixture.Cleaner.CleanAsync(new(OlderThanDays: 0), TestContext.Current.CancellationToken);

        Assert.False(result.HasFailures);
        Assert.Contains("buildpane stop", Assert.Single(result.Skipped).Reason);
        Assert.Empty(result.Removed);
        Assert.True(Directory.Exists(folder));
    }

    [Fact]
    public async Task Paused_supervisor_under_a_running_daemon_can_be_cleaned_only_when_its_runner_lock_is_free()
    {
        using var fixture = new Fixture();
        fixture.Profile = fixture.Profile with { Paused = true };
        string folder = fixture.Folder("repo");
        string file = Path.Combine(folder, "old");
        File.WriteAllText(file, "old");
        Date(folder, -20);
        var paths = new AppPaths(Path.Combine(fixture.Root, "state"));
        var locks = new BuildPane.Runner.Supervision.SupervisorLock(paths, Path.Combine(fixture.Root, "locks"));
        var services = RunnerSupervisorTests.Services(paths) with { Lock = locks };
        await using var supervisor = new BuildPane.Runner.Supervision.RunnerSupervisor(fixture.Profile, new(), services);
        await supervisor.StartAsync(TestContext.Current.CancellationToken);
        var bridge = new BuildPane.Platform.Ipc.RunnerBridge(paths, "1", TimeProvider.System);
        var source = new FakeSource(RunnerStatus.Paused, () => supervisor.State.Status, live: true);
        using var stop = new CancellationTokenSource();
        Task daemon = bridge.ServeAsync(source, stop.Token);
        try
        {
            for (int i = 0; i < 100; i++)
            {
                var connected = await bridge.ConnectAsync(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);
                if (connected.Status == BridgeConnectStatus.Connected)
                {
                    await connected.Source!.DisposeAsync();
                    break;
                }
                if (i == 99) Assert.Fail("Daemon did not start.");
                await Task.Delay(10, TestContext.Current.CancellationToken);
            }
            var cleaner = new RunnerCleaner(new FakeConfig(() => [fixture.Profile]), locks, TimeProvider.System, _ => false, bridge);
            var other = new BuildPane.Runner.Supervision.SupervisorLock(paths, Path.Combine(fixture.Root, "locks"));
            using (IDisposable? held = other.TryAcquireRunner(fixture.Profile))
            {
                Assert.NotNull(held);
                CleanResult skipped = await cleaner.CleanAsync(new(OlderThanDays: 0), TestContext.Current.CancellationToken);
                Assert.False(skipped.HasFailures);
                Assert.Empty(skipped.Removed);
                Assert.Contains("buildpane stop", Assert.Single(skipped.Skipped).Reason);
                Assert.True(File.Exists(file));
            }
            CleanResult cleaned = await cleaner.CleanAsync(new(OlderThanDays: 0), TestContext.Current.CancellationToken);
            Assert.False(cleaned.HasFailures);
            Assert.Contains(cleaned.Removed, item => item.Path == folder);
            Assert.False(Directory.Exists(folder));
            Assert.Equal(RunnerStatus.Paused, supervisor.State.Status);
        }
        finally
        {
            await stop.CancelAsync();
            await daemon.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task Paused_daemon_still_skips_an_external_listener_or_worker()
    {
        using var fixture = new Fixture();
        string folder = fixture.Folder("repo");
        File.WriteAllText(Path.Combine(folder, "keep"), "keep");
        Date(folder, -20);
        fixture.Bridge.State = RunnerStatus.Paused;
        fixture.Active = true;

        CleanResult result = await fixture.Cleaner.CleanAsync(new(OlderThanDays: 0), TestContext.Current.CancellationToken);

        Assert.False(result.HasFailures);
        Assert.Contains("outside BuildPane", Assert.Single(result.Skipped).Reason);
        Assert.True(Directory.Exists(folder));
    }

    [Fact]
    public async Task Resume_waits_for_cleanup_and_starts_exactly_once()
    {
        using var fixture = new Fixture();
        string folder = fixture.Folder("repo");
        File.WriteAllText(Path.Combine(folder, "old"), "old");
        Date(folder, -20);
        fixture.Profile = fixture.Profile with { Paused = true };
        fixture.Bridge.State = RunnerStatus.Paused;
        var paths = new AppPaths(Path.Combine(fixture.Root, "state"));
        var locks = new BuildPane.Runner.Supervision.SupervisorLock(paths, Path.Combine(fixture.Root, "locks"));
        var processes = new RunnerSupervisorTests.Processes(new RunnerSupervisorTests.Child(0, ["Listening for Jobs"], hold: true));
        await using var supervisor = new BuildPane.Runner.Supervision.RunnerSupervisor(fixture.Profile, new(),
            RunnerSupervisorTests.Services(paths) with { Processes = processes, Lock = locks });
        await supervisor.StartAsync(TestContext.Current.CancellationToken);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        var cleaner = new RunnerCleaner(new FakeConfig(() => [fixture.Profile]), locks, TimeProvider.System, _ =>
        {
            if (Interlocked.Increment(ref calls) == 4)
            {
                entered.TrySetResult();
                if (!release.Task.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("Cleanup was not released.");
            }
            return false;
        }, fixture.Bridge);
        Task<CleanResult> cleaning = Task.Run(() => cleaner.CleanAsync(new(OlderThanDays: 0), TestContext.Current.CancellationToken));
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            Task resume = supervisor.SetPausedAsync(false, TestContext.Current.CancellationToken);
            await resume.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            await Task.Delay(150, TestContext.Current.CancellationToken);
            Assert.Equal(0, processes.Count);
            release.TrySetResult();
            CleanResult result = await cleaning.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            await RunnerSupervisorTests.UntilAsync(() => supervisor.State.Status == RunnerStatus.Listening);
            Assert.False(result.HasFailures);
            Assert.False(Directory.Exists(folder));
            Assert.Equal(1, processes.Count);
        }
        finally { release.TrySetResult(); await supervisor.StopAsync(StopMode.CancelJobs, TestContext.Current.CancellationToken); }
    }

    [Fact]
    public async Task Unsafe_roots_and_links_are_not_followed()
    {
        using var fixture = new Fixture();
        fixture.Profile = fixture.Profile with { WorkDirectory = fixture.Root };
        CleanResult unsafeRoot = await fixture.Cleaner.CleanAsync(new(DryRun: true), TestContext.Current.CancellationToken);
        Assert.True(unsafeRoot.HasFailures);
        Assert.Contains("installation", unsafeRoot.Skipped[0].Reason);
        fixture.Profile = fixture.Profile with { WorkDirectory = "_work" };
        string outside = Path.Combine(fixture.Root, "outside"); Directory.CreateDirectory(outside);
        string target = Path.Combine(outside, "keep"); File.WriteAllText(target, "keep"); Date(target, -20);
        if (OperatingSystem.IsWindows())
        {
            try { Directory.CreateSymbolicLink(Path.Combine(fixture.Work, "link"), outside); }
            catch (UnauthorizedAccessException) { return; }
        }
        else Directory.CreateSymbolicLink(Path.Combine(fixture.Work, "link"), outside);
        Date(Path.Combine(fixture.Work, "link"), -20);
        CleanResult linked = await fixture.Cleaner.CleanAsync(new(), TestContext.Current.CancellationToken);
        Assert.False(linked.HasFailures);
        Assert.True(File.Exists(target));
        Assert.False(Directory.Exists(Path.Combine(fixture.Work, "link")));
    }

    [Fact]
    public async Task Locked_file_is_reported_and_sibling_is_removed()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var fixture = new Fixture();
        string folder = fixture.Folder("repo");
        string locked = Path.Combine(folder, "locked"); File.WriteAllText(locked, "locked"); Date(locked, -20);
        string free = Path.Combine(folder, "free"); File.WriteAllText(free, "free"); Date(free, -20);
        Date(folder, -20);
        using var handle = new FileStream(locked, FileMode.Open, FileAccess.Read, FileShare.None);
        CleanResult result = await fixture.Cleaner.CleanAsync(new(), TestContext.Current.CancellationToken);
        Assert.True(result.HasFailures);
        Assert.Contains(result.Skipped, item => item.Path == locked && item.Failed == true);
        Assert.False(File.Exists(free));
        Assert.True(File.Exists(locked));
        Assert.Equal(4, result.ReclaimedBytes);
    }

    [Fact]
    public async Task Read_only_files_and_nested_links_are_removed_without_following_targets()
    {
        using var fixture = new Fixture();
        string folder = fixture.Folder("repo");
        string file = Path.Combine(folder, "read-only"); File.WriteAllText(file, "data"); File.SetAttributes(file, FileAttributes.ReadOnly); Date(file, -20);
        string outside = Path.Combine(fixture.Root, "outside"); Directory.CreateDirectory(outside);
        string target = Path.Combine(outside, "keep"); File.WriteAllText(target, "keep"); Date(target, -20);
        try { Directory.CreateSymbolicLink(Path.Combine(folder, "link"), outside); }
        catch (UnauthorizedAccessException) when (OperatingSystem.IsWindows()) { }
        if (Directory.Exists(Path.Combine(folder, "link"))) Date(Path.Combine(folder, "link"), -20);
        Date(folder, -20);
        CleanResult result = await fixture.Cleaner.CleanAsync(new(), TestContext.Current.CancellationToken);
        Assert.False(result.HasFailures);
        Assert.False(Directory.Exists(folder));
        Assert.True(File.Exists(target));
    }

    [Fact]
    public async Task Missing_and_custom_work_are_handled_and_runner_selection_is_exact()
    {
        using var fixture = new Fixture();
        fixture.Profile = fixture.Profile with { WorkDirectory = Path.Combine(fixture.Root, "custom") };
        CleanResult missing = await fixture.Cleaner.CleanAsync(new(DiagOnly: false), TestContext.Current.CancellationToken);
        Assert.False(missing.HasFailures);
        Assert.Contains("missing", missing.Skipped[0].Reason);
        Directory.CreateDirectory(Path.Combine(fixture.Root, "custom", "repo"));
        string file = Path.Combine(fixture.Root, "custom", "repo", "old"); File.WriteAllText(file, "data"); Date(file, -20);
        Date(Path.GetDirectoryName(file)!, -20);
        CleanResult custom = await fixture.Cleaner.CleanAsync(new(RunnerId: "r"), TestContext.Current.CancellationToken);
        Assert.False(File.Exists(file));
        Assert.Contains(custom.Removed, item => item.Path == Path.GetDirectoryName(file));
        await Assert.ThrowsAsync<BuildPaneException>(() => fixture.Cleaner.CleanAsync(new(RunnerId: "missing"), TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData("bin")]
    [InlineData("externals")]
    [InlineData("_diag")]
    public async Task Reserved_runner_directories_are_refused_even_when_empty(string name)
    {
        using var fixture = new Fixture();
        string reserved = Path.Combine(fixture.Profile.InstallDirectory, name);
        string folder = Path.Combine(reserved, "old");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "keep"), "keep");
        Date(folder, -20);
        fixture.Profile = fixture.Profile with { WorkDirectory = name };
        CleanResult result = await fixture.Cleaner.CleanAsync(new(OlderThanDays: 0), TestContext.Current.CancellationToken);
        Assert.True(result.HasFailures);
        Assert.Contains("reserved", result.Skipped[0].Reason);
        Assert.True(Directory.Exists(folder));
    }

    [Fact]
    public async Task Work_folders_overlapping_other_configured_runners_are_refused()
    {
        using var fixture = new Fixture();
        string shared = Path.Combine(fixture.Root, "shared");
        string repo = Path.Combine(shared, "repo");
        Directory.CreateDirectory(repo);
        File.WriteAllText(Path.Combine(repo, "keep"), "keep");
        Date(repo, -20);
        fixture.Profile = fixture.Profile with { WorkDirectory = shared };
        fixture.Others.Add(fixture.Profile with { Id = "other", InstallDirectory = Path.Combine(fixture.Root, "other"), WorkDirectory = shared });
        CleanResult sharedResult = await fixture.Cleaner.CleanAsync(new(RunnerId: "r", OlderThanDays: 0), TestContext.Current.CancellationToken);
        Assert.True(sharedResult.HasFailures);
        Assert.Contains("other", sharedResult.Skipped[0].Reason);
        Assert.True(File.Exists(Path.Combine(repo, "keep")));
        fixture.Others.Clear();
        fixture.Others.Add(fixture.Profile with { Id = "other", InstallDirectory = Path.Combine(shared, "runner"), WorkDirectory = "custom" });
        Directory.CreateDirectory(Path.Combine(shared, "runner"));
        CleanResult installation = await fixture.Cleaner.CleanAsync(new(RunnerId: "r", OlderThanDays: 0), TestContext.Current.CancellationToken);
        Assert.True(installation.HasFailures);
        Assert.Contains("installation", installation.Skipped[0].Reason);
    }

    [Fact]
    public async Task Top_level_entries_containing_runner_files_are_preserved_even_when_not_configured()
    {
        using var fixture = new Fixture();
        string nested = fixture.Folder("repo", "runner");
        Directory.CreateDirectory(Path.Combine(nested, "bin"));
        File.WriteAllText(Path.Combine(nested, ".runner"), "keep");
        File.WriteAllText(Path.Combine(nested, "bin", "Runner.Listener.exe"), "keep");
        Date(nested, -20);
        Date(Path.GetDirectoryName(nested)!, -20);
        string old = fixture.Folder("old");
        File.WriteAllText(Path.Combine(old, "data"), "data"); Date(old, -20);
        CleanResult result = await fixture.Cleaner.CleanAsync(new(OlderThanDays: 0), TestContext.Current.CancellationToken);
        Assert.True(result.HasFailures);
        Assert.Contains(result.Skipped, item => item.Path == Path.GetDirectoryName(nested) && item.Reason!.Contains("runner files", StringComparison.Ordinal));
        Assert.True(File.Exists(Path.Combine(nested, ".runner")));
        Assert.True(File.Exists(Path.Combine(nested, "bin", "Runner.Listener.exe")));
        Assert.False(Directory.Exists(old));
    }

    [Fact]
    public async Task Linked_parents_are_resolved_before_installation_and_reserved_comparisons()
    {
        using var fixture = new Fixture();
        string parent = Path.Combine(fixture.Root, "alias");
        Link(parent, fixture.Root);
        string install = fixture.Profile.InstallDirectory;
        foreach (string name in new[] { "externals", "bin", "_diag" })
        {
            string target = Path.Combine(install, name, "old");
            Directory.CreateDirectory(target);
            File.WriteAllText(Path.Combine(target, "keep"), "keep");
            Date(target, -20);
            fixture.Profile = fixture.Profile with { WorkDirectory = Path.Combine(parent, "runner", name) };
            CleanResult result = await fixture.Cleaner.CleanAsync(new(OlderThanDays: 0), TestContext.Current.CancellationToken);
            Assert.True(result.HasFailures);
            Assert.Contains("reserved", result.Skipped[0].Reason);
            Assert.True(File.Exists(Path.Combine(target, "keep")));
        }
        fixture.Profile = fixture.Profile with { WorkDirectory = Path.Combine(parent, "runner") };
        CleanResult installation = await fixture.Cleaner.CleanAsync(new(OlderThanDays: 0), TestContext.Current.CancellationToken);
        Assert.True(installation.HasFailures);
        Assert.Contains("installation", installation.Skipped[0].Reason);
        Assert.True(Directory.Exists(Path.Combine(install, "externals", "old")));
    }

    [Fact]
    public async Task Two_hop_link_targets_are_resolved_before_protecting_reserved_folders()
    {
        using var fixture = new Fixture();
        string inner = Path.Combine(fixture.Root, "inner");
        string outer = Path.Combine(fixture.Root, "outer");
        Link(inner, fixture.Root);
        Link(outer, Path.Combine(inner, "runner"));
        string target = Path.Combine(fixture.Profile.InstallDirectory, "externals", "old");
        Directory.CreateDirectory(target);
        File.WriteAllText(Path.Combine(target, "keep"), "keep");
        Date(target, -20);
        fixture.Profile = fixture.Profile with { WorkDirectory = Path.Combine(outer, "externals") };

        CleanResult result = await fixture.Cleaner.CleanAsync(new(OlderThanDays: 0), TestContext.Current.CancellationToken);

        Assert.True(result.HasFailures);
        Assert.Contains("reserved", result.Skipped[0].Reason);
        Assert.True(File.Exists(Path.Combine(target, "keep")));
    }

    [Fact]
    public async Task Parent_segments_after_linked_installations_preserve_another_active_runners_work()
    {
        using var fixture = new Fixture();
        string real = Path.Combine(fixture.Root, "real");
        string links = Path.Combine(fixture.Root, "links");
        string a = Path.Combine(real, "a");
        string b = Path.Combine(real, "b");
        Directory.CreateDirectory(a);
        Directory.CreateDirectory(b);
        Directory.CreateDirectory(links);
        Link(Path.Combine(links, "a"), a);
        Link(Path.Combine(links, "b"), b);
        string shared = Path.Combine(links, "shared", "repo");
        Directory.CreateDirectory(shared);
        string job = Path.Combine(shared, "keep");
        File.WriteAllText(job, "keep");
        Date(shared, -20);
        fixture.Profile = fixture.Profile with { InstallDirectory = Path.Combine(links, "a"), WorkDirectory = "../shared" };
        fixture.Others.Add(fixture.Profile with { Id = "other", InstallDirectory = Path.Combine(links, "b") });
        fixture.Activity = profile => profile.Id == "other";

        CleanResult result = await fixture.Cleaner.CleanAsync(new(RunnerId: "r", OlderThanDays: 0), TestContext.Current.CancellationToken);

        Assert.True(result.HasFailures);
        Assert.Contains(result.Skipped, item => item.Failed == true && item.Reason!.Contains("other", StringComparison.Ordinal));
        Assert.True(File.Exists(job));
    }

    [Fact]
    public async Task Parent_segment_after_a_linked_installation_parent_does_not_bypass_reserved_folders()
    {
        using var fixture = new Fixture();
        string elsewhere = Path.Combine(fixture.Root, "elsewhere", "nested");
        Directory.CreateDirectory(elsewhere);
        string alias = Path.Combine(fixture.Root, "alias");
        Link(alias, elsewhere);
        string reserved = Path.Combine(fixture.Profile.InstallDirectory, "externals", "old");
        Directory.CreateDirectory(reserved);
        string file = Path.Combine(reserved, "keep");
        File.WriteAllText(file, "keep");
        Date(reserved, -20);
        fixture.Profile = fixture.Profile with { InstallDirectory = Path.Combine(alias, "..", "runner"), WorkDirectory = "externals" };

        CleanResult result = await fixture.Cleaner.CleanAsync(new(OlderThanDays: 0), TestContext.Current.CancellationToken);

        Assert.True(result.HasFailures);
        Assert.Contains(result.Skipped, item => item.Failed == true && item.Reason!.Contains("reserved", StringComparison.Ordinal));
        Assert.True(File.Exists(file));
    }

    [Fact]
    public async Task External_activity_is_checked_after_lock_and_immediately_before_each_deletion()
    {
        using var fixture = new Fixture();
        string first = fixture.Folder("first");
        string second = fixture.Folder("second");
        File.WriteAllText(Path.Combine(first, "keep"), "keep");
        File.WriteAllText(Path.Combine(second, "keep"), "keep");
        Date(first, -20); Date(second, -20);
        int calls = 0;
        fixture.Activity = _ => ++calls == 2;
        CleanResult afterLock = await fixture.Cleaner.CleanAsync(new(OlderThanDays: 0), TestContext.Current.CancellationToken);
        Assert.Equal(2, calls);
        Assert.Contains("outside BuildPane", afterLock.Skipped[0].Reason);
        Assert.True(Directory.Exists(first));
        calls = 0;
        fixture.Activity = _ => ++calls == 4;
        CleanResult beforeDeletion = await fixture.Cleaner.CleanAsync(new(OlderThanDays: 0), TestContext.Current.CancellationToken);
        Assert.Equal(4, calls);
        Assert.Contains("outside BuildPane", beforeDeletion.Skipped[0].Reason);
        Assert.True(Directory.Exists(first));
        Assert.True(Directory.Exists(second));
    }

    [Fact]
    public async Task Recent_top_level_folder_and_loose_files_are_preserved_and_reported()
    {
        using var fixture = new Fixture();
        string recent = fixture.Folder("recent");
        File.WriteAllText(Path.Combine(recent, "old"), "old");
        Date(Path.Combine(recent, "old"), -20);
        Date(recent, -1);
        File.WriteAllText(Path.Combine(fixture.Work, "loose"), "keep");
        CleanResult result = await fixture.Cleaner.CleanAsync(new(), TestContext.Current.CancellationToken);
        Assert.False(result.HasFailures);
        Assert.Contains(result.Skipped, item => item.Path == recent && item.Reason!.Contains("age", StringComparison.Ordinal));
        Assert.Contains(result.Skipped, item => item.Path == Path.Combine(fixture.Work, "loose") && item.Reason!.Contains("Loose", StringComparison.Ordinal));
        Assert.True(File.Exists(Path.Combine(recent, "old")));
        Assert.True(File.Exists(Path.Combine(fixture.Work, "loose")));
    }

    [Fact]
    public void External_activity_compares_real_paths_through_linked_parents()
    {
        using var fixture = new Fixture();
        string alias = Path.Combine(fixture.Root, "alias");
        Link(alias, fixture.Root);
        string configured = Path.Combine(alias, "runner");
        string executable = Path.Combine(fixture.Profile.InstallDirectory, "bin", "Runner.Listener.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(executable)!);
        File.WriteAllText(executable, "fixture");
        Assert.True(RunnerActivity.Matches(executable, configured));
        Assert.True(RunnerActivity.Matches(Path.Combine(configured, "bin", "Runner.Listener.exe"), fixture.Profile.InstallDirectory));
        Assert.False(RunnerActivity.Matches(executable, Path.Combine(fixture.Root, "runner-other")));
    }

    [Fact]
    public void External_activity_compares_real_paths_through_two_hop_link_targets()
    {
        using var fixture = new Fixture();
        string inner = Path.Combine(fixture.Root, "inner");
        string outer = Path.Combine(fixture.Root, "outer");
        Link(inner, fixture.Root);
        Link(outer, Path.Combine(inner, "runner"));
        string executable = Path.Combine(fixture.Profile.InstallDirectory, "bin", "Runner.Listener");
        Directory.CreateDirectory(Path.GetDirectoryName(executable)!);
        File.WriteAllText(executable, "fixture");

        Assert.True(RunnerActivity.Matches(executable, outer));
        Assert.True(RunnerActivity.Matches(Path.Combine(outer, "bin", "Runner.Listener"), fixture.Profile.InstallDirectory));
        Assert.False(RunnerActivity.Matches(executable, Path.Combine(fixture.Root, "runner-other")));
    }

    [Fact]
    public async Task A_link_loop_refuses_to_clean()
    {
        using var fixture = new Fixture();
        string first = Path.Combine(fixture.Root, "first");
        string second = Path.Combine(fixture.Root, "second");
        Link(first, second);
        Link(second, first);
        fixture.Profile = fixture.Profile with { WorkDirectory = Path.Combine(first, "work") };

        CleanResult result = await fixture.Cleaner.CleanAsync(new(OlderThanDays: 0), TestContext.Current.CancellationToken);

        Assert.True(result.HasFailures);
        Assert.Contains("Could not verify work folder", result.Skipped[0].Reason);
        Assert.Contains("Too many links", result.Skipped[0].Reason);
    }

    [Fact]
    public async Task Unreadable_processes_are_ignored_only_after_they_exit()
    {
        using var current = System.Diagnostics.Process.GetCurrentProcess();
        Assert.False(RunnerActivity.Exited(current));
        var start = new System.Diagnostics.ProcessStartInfo(OperatingSystem.IsWindows() ? "cmd.exe" : "/bin/sh")
        { UseShellExecute = false };
        if (OperatingSystem.IsWindows()) { start.ArgumentList.Add("/d"); start.ArgumentList.Add("/c"); start.ArgumentList.Add("exit 0"); }
        else { start.ArgumentList.Add("-c"); start.ArgumentList.Add("exit 0"); }
        using var exited = System.Diagnostics.Process.Start(start) ?? throw new InvalidOperationException("Could not start exit fixture.");
        await exited.WaitForExitAsync(TestContext.Current.CancellationToken);
        Assert.True(RunnerActivity.Exited(exited));
    }

    [Fact]
    public async Task External_listener_process_is_detected_through_a_configured_link()
    {
        using var fixture = new Fixture();
        string alias = Path.Combine(fixture.Root, "alias");
        Link(alias, fixture.Root);
        string bin = Path.Combine(fixture.Profile.InstallDirectory, "bin");
        Directory.CreateDirectory(bin);
        string executable = Path.Combine(bin, OperatingSystem.IsWindows() ? "Runner.Listener.exe" : "Runner.Listener");
        string source = Path.Combine(AppContext.BaseDirectory, "BuildPane.FakeListener");
        File.Copy(source + (OperatingSystem.IsWindows() ? ".exe" : ""), executable);
        foreach (string extension in new[] { ".dll", ".deps.json", ".runtimeconfig.json" })
            File.Copy(source + extension, Path.Combine(bin, "BuildPane.FakeListener" + extension));
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(executable, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        string state = Path.Combine(fixture.Root, "state");
        var start = new System.Diagnostics.ProcessStartInfo(executable) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        start.ArgumentList.Add("run");
        start.ArgumentList.Add("--state-directory");
        start.ArgumentList.Add(state);
        using var process = System.Diagnostics.Process.Start(start) ?? throw new InvalidOperationException("Could not start listener fixture.");
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            while (!File.Exists(Path.Combine(state, "listening")) && !process.HasExited)
                await Task.Delay(25, timeout.Token);
            if (process.HasExited)
                Assert.Fail("Fake listener exited before becoming ready: " + await process.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken));
            Assert.True(File.Exists(Path.Combine(state, "listening")));
            Assert.True(RunnerActivity.IsRunning(fixture.Profile));
            Assert.True(RunnerActivity.IsRunning(fixture.Profile with { InstallDirectory = Path.Combine(alias, "runner") }));
        }
        finally
        {
            if (!process.HasExited) process.Kill(true);
            process.WaitForExit(5000);
        }
    }

    private static void Date(string path, int days)
    {
        var value = DateTime.UtcNow.AddDays(days);
        if (Directory.Exists(path)) Directory.SetLastWriteTimeUtc(path, value);
        else File.SetLastWriteTimeUtc(path, value);
    }

    private static void Link(string link, string target)
    {
        if (!OperatingSystem.IsWindows()) { Directory.CreateSymbolicLink(link, target); return; }
        using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe")
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
            ArgumentList = { "/d", "/c", "mklink", "/J", link, target },
        }) ?? throw new InvalidOperationException("Could not start mklink.");
        process.WaitForExit(5000);
        Assert.Equal(0, process.ExitCode);
    }

    private sealed class Fixture : IDisposable
    {
        internal string Root { get; } = Path.Combine(Path.GetTempPath(), "bp-" + Guid.NewGuid().ToString("N")[..10]);
        internal string Work => Path.Combine(Root, "runner", "_work");
        internal RunnerProfile Profile { get; set; }
        internal List<RunnerProfile> Others { get; } = [];
        internal bool Active { get; set; }
        internal Func<RunnerProfile, bool>? Activity { get; set; }
        internal FakeLock Lock { get; } = new();
        internal FakeBridge Bridge { get; } = new();
        internal RunnerCleaner Cleaner { get; }
        internal Fixture()
        {
            Directory.CreateDirectory(Root);
            Profile = new() { Id = "r", Name = "R", Scope = RunnerScope.Repository, Target = "o/r", InstallDirectory = Path.Combine(Root, "runner") };
            Directory.CreateDirectory(Work);
            var config = new FakeConfig(() => [Profile, .. Others]);
            Cleaner = new(config, Lock, TimeProvider.System, profile => Activity?.Invoke(profile) ?? Active, Bridge);
        }
        internal string Folder(params string[] parts) { string path = Path.Combine([Work, .. parts]); Directory.CreateDirectory(path); return path; }
        internal string Diag(string name, int days) { string path = Path.Combine(Root, "runner", "_diag", name); Directory.CreateDirectory(Path.GetDirectoryName(path)!); File.WriteAllText(path, "log"); Date(path, days); return path; }
        public void Dispose() { if (Directory.Exists(Root)) Directory.Delete(Root, true); }
    }

    private sealed class FakeConfig(Func<RunnerProfile[]> profiles) : IConfigStore
    {
        public Task<BuildPaneConfig> LoadAsync(CancellationToken cancellationToken = default) => Task.FromResult(new BuildPaneConfig { Runners = profiles() });
        public Task<BuildPaneConfig> UpdateAsync(Func<BuildPaneConfig, BuildPaneConfig> update, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class FakeLock : ISupervisorLock
    {
        internal bool Available { get; set; } = true;
        public IDisposable? TryAcquire() => Available ? new Lease() : null;
        public IDisposable? TryAcquireRunner(RunnerProfile profile) => TryAcquire();
        public IDisposable? TryAcquireCleaning(RunnerProfile profile) => new Lease();
        public bool IsHeld() => !Available;
        private sealed class Lease : IDisposable { public void Dispose() { } }
    }

    private sealed class FakeBridge : IRunnerBridge
    {
        internal RunnerStatus? State { get; set; }
        public Task<BridgeConnection> ConnectAsync(TimeSpan timeout, CancellationToken cancellationToken = default) =>
            Task.FromResult(State is null ? new BridgeConnection(BridgeConnectStatus.NotRunning) : new BridgeConnection(BridgeConnectStatus.Connected, new FakeSource(State.Value)));
        public Task ServeAsync(IDashboardSource source, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class FakeSource(RunnerStatus status, Func<RunnerStatus>? statusProvider = null, bool live = false) : IDashboardSource
    {
        private readonly TaskCompletionSource<string?> completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly DashboardSnapshot initial = new() { CapturedAt = DateTimeOffset.UtcNow, StartedAt = DateTimeOffset.UtcNow, Version = "1", ProcessId = 1,
            Runners = [new() { RunnerId = "r", Name = "R", Target = "o/r", Status = status, ChangedAt = DateTimeOffset.UtcNow }] };
        public DashboardMode Mode => DashboardMode.Attached;
        public DashboardSnapshot Current => statusProvider is null ? initial : initial with { Runners = [initial.Runners[0] with { Status = statusProvider() }] };
        public Task<string?> Completion => live ? completion.Task : Task.FromResult<string?>(null);
        public async IAsyncEnumerable<LogEntry> ReadLogsAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        { await Task.CompletedTask; yield break; }
        public Task<DashboardCommandResult> SendAsync(DashboardCommand command, CancellationToken cancellationToken = default) => Task.FromResult(new DashboardCommandResult(false));
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
