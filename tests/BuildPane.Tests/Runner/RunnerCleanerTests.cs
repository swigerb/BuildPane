using BuildPane.Core.Abstractions;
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
        File.WriteAllText(file, "12345"); Date(file, -20);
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
        CleanResult custom = await fixture.Cleaner.CleanAsync(new(RunnerId: "r"), TestContext.Current.CancellationToken);
        Assert.False(File.Exists(file));
        Assert.Contains(custom.Removed, item => item.Path == Path.GetDirectoryName(file));
        await Assert.ThrowsAsync<BuildPaneException>(() => fixture.Cleaner.CleanAsync(new(RunnerId: "missing"), TestContext.Current.CancellationToken));
    }

    private static void Date(string path, int days)
    {
        var value = DateTime.UtcNow.AddDays(days);
        if (Directory.Exists(path)) Directory.SetLastWriteTimeUtc(path, value);
        else File.SetLastWriteTimeUtc(path, value);
    }

    private sealed class Fixture : IDisposable
    {
        internal string Root { get; } = Path.Combine(Path.GetTempPath(), "bp-" + Guid.NewGuid().ToString("N")[..10]);
        internal string Work => Path.Combine(Root, "runner", "_work");
        internal RunnerProfile Profile { get; set; }
        internal bool Active { get; set; }
        internal FakeLock Lock { get; } = new();
        internal RunnerCleaner Cleaner { get; }
        internal Fixture()
        {
            Directory.CreateDirectory(Root);
            Profile = new() { Id = "r", Name = "R", Scope = RunnerScope.Repository, Target = "o/r", InstallDirectory = Path.Combine(Root, "runner") };
            Directory.CreateDirectory(Work);
            var config = new FakeConfig(() => Profile);
            Cleaner = new(config, Lock, TimeProvider.System, _ => Active);
        }
        internal string Folder(params string[] parts) { string path = Path.Combine([Work, .. parts]); Directory.CreateDirectory(path); return path; }
        internal string Diag(string name, int days) { string path = Path.Combine(Root, "runner", "_diag", name); Directory.CreateDirectory(Path.GetDirectoryName(path)!); File.WriteAllText(path, "log"); Date(path, days); return path; }
        public void Dispose() { if (Directory.Exists(Root)) Directory.Delete(Root, true); }
    }

    private sealed class FakeConfig(Func<RunnerProfile> profile) : IConfigStore
    {
        public Task<BuildPaneConfig> LoadAsync(CancellationToken cancellationToken = default) => Task.FromResult(new BuildPaneConfig { Runners = [profile()] });
        public Task<BuildPaneConfig> UpdateAsync(Func<BuildPaneConfig, BuildPaneConfig> update, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class FakeLock : ISupervisorLock
    {
        internal bool Available { get; set; } = true;
        public IDisposable? TryAcquire() => Available ? new Lease() : null;
        public IDisposable? TryAcquireRunner(RunnerProfile profile) => TryAcquire();
        public bool IsHeld() => !Available;
        private sealed class Lease : IDisposable { public void Dispose() { } }
    }
}
