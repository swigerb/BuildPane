using BuildPane.Core.Abstractions;
using BuildPane.Core.Configuration;
using BuildPane.Core.Models;
using BuildPane.Runner.Hooks;
using BuildPane.Runner.Provisioning;
using BuildPane.Runner.Supervision;

namespace BuildPane.Tests.Runner;

public sealed class RunnerImporterTests
{
    private const string Settings = """
        {
          "agentId": 23,
          "agentName": "OFFICE-PC",
          "poolId": 1,
          "poolName": "Default",
          "serverUrl": "https://pipelines.example.test/",
          "gitHubUrl": "https://github.com/octo/api",
          "workFolder": "_work"
        }
        """;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Import_keeps_existing_hooks_chained_and_removal_restores_them_and_the_folder()
    {
        using var home = new Home();
        string original = Path.Combine(home.Folder, OperatingSystem.IsWindows() ? "mine.ps1" : "mine.sh");
        File.WriteAllText(original, "exit 0\n");
        string environment = Path.Combine(home.Folder, ".env");
        File.WriteAllLines(environment, ["LANG=C.UTF-8", "ACTIONS_RUNNER_HOOK_JOB_STARTED=" + original]);
        // Reading or replacing these would fail or be noticed.
        foreach (string name in new[] { ".credentials", ".credentials_rsaparams" }) File.WriteAllText(Path.Combine(home.Folder, name), "not JSON");
        using var credentials = new FileStream(Path.Combine(home.Folder, ".credentials"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        using var key = new FileStream(Path.Combine(home.Folder, ".credentials_rsaparams"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        InstalledRunner found = await home.Importer.InspectAsync(home.Folder, Token);
        Assert.Equal(23, found.AgentId);
        Assert.Equal("OFFICE-PC", found.Name);
        Assert.Equal("_work", found.WorkDirectory);
        Assert.Null(found.RunnerGroup);
        ImportResult result = await home.Importer.ImportAsync(Home.Request(found) with { Labels = ["gpu"] }, Token);
        Assert.Equal(HookInstallState.Installed, result.Hooks.State);
        Assert.True(result.Hooks.ChainsExistingHooks);
        RunnerProfile saved = Assert.Single((await home.Config.LoadAsync(Token)).Runners);
        Assert.Equal(("office-pc", "OFFICE-PC", RunnerScope.Repository, "octo/api", "https://github.com"), (saved.Id, saved.Name, saved.Scope, saved.Target, saved.GitHubUrl));
        Assert.Equal(["gpu"], saved.Labels);
        Assert.Equal(home.Folder, saved.InstallDirectory);
        Assert.Contains("LANG=C.UTF-8", File.ReadAllLines(environment));
        Assert.DoesNotContain("ACTIONS_RUNNER_HOOK_JOB_STARTED=" + original, File.ReadAllLines(environment));

        var registrar = new RunnerManagerTests.Registrar { FileRegistration = true };
        var manager = new RunnerManager(home.Config, new RunnerManagerTests.Downloader(), registrar, new RunnerManagerTests.GitHub(), home.Hooks, home.Locks, home.Paths);
        await manager.RemoveAsync(saved.Id, null, false, cancellationToken: Token);
        Assert.True(registrar.Removed);
        Assert.True(File.Exists(original));
        Assert.True(File.Exists(home.Listener));
        Assert.Contains("ACTIONS_RUNNER_HOOK_JOB_STARTED=" + original, File.ReadAllLines(environment));
        Assert.Empty((await home.Config.LoadAsync(Token)).Runners);
    }

    [Fact]
    public async Task A_marker_left_by_an_earlier_runner_does_not_delete_an_imported_folder()
    {
        using var home = new Home();
        home.Paths.EnsureCreated();
        string marker = Path.Combine(home.Paths.StateDirectory, "office-pc.owned");
        File.WriteAllText(marker, Path.Combine(home.Paths.RunnersDirectory, "office-pc"));
        await home.ImportAsync();
        var manager = new RunnerManager(home.Config, new RunnerManagerTests.Downloader(), new RunnerManagerTests.Registrar { FileRegistration = true }, new RunnerManagerTests.GitHub(), home.Hooks, home.Locks, home.Paths);
        await manager.RemoveAsync("office-pc", null, false, cancellationToken: Token);
        Assert.True(File.Exists(home.Listener));
        Assert.False(File.Exists(marker));
    }

    [Fact]
    public async Task Updating_an_imported_runner_keeps_the_files_BuildPane_does_not_know()
    {
        using var home = new Home();
        Directory.CreateDirectory(Path.Combine(home.Folder, "notes", "nested"));
        File.WriteAllText(Path.Combine(home.Folder, "notes", "nested", "keep.txt"), "mine");
        File.WriteAllText(Path.Combine(home.Folder, ".runner_migrated"), "migrated");
        File.WriteAllText(Path.Combine(home.Folder, "new"), "old");
        Directory.CreateDirectory(Path.Combine(home.Folder, "bin.2.300.0"));
        Directory.CreateDirectory(Path.Combine(home.Folder, "bin.backup"));
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(Path.Combine(home.Folder, "notes"), UnixFileMode.UserRead | UnixFileMode.UserExecute | UnixFileMode.UserWrite);
            Directory.CreateSymbolicLink(Path.Combine(home.Folder, "linked"), Path.Combine(home.Root, "nowhere"));
        }
        Directory.CreateDirectory(Path.Combine(home.Folder, "_work", "repo"));
        await home.ImportAsync();
        var manager = new RunnerManager(home.Config, new RunnerManagerTests.Downloader(), new RunnerManagerTests.Registrar(), new RunnerManagerTests.GitHub(), home.Hooks, home.Locks, home.Paths);
        await manager.UpdateAsync("office-pc", cancellationToken: Token);
        Assert.Equal("mine", File.ReadAllText(Path.Combine(home.Folder, "notes", "nested", "keep.txt")));
        Assert.Equal("migrated", File.ReadAllText(Path.Combine(home.Folder, ".runner_migrated")));
        Assert.Equal("new", File.ReadAllText(Path.Combine(home.Folder, "new")));
        Assert.True(Directory.Exists(Path.Combine(home.Folder, "_work", "repo")));
        Assert.False(Directory.Exists(Path.Combine(home.Folder, "bin.2.300.0")));
        Assert.True(Directory.Exists(Path.Combine(home.Folder, "bin.backup")));
        if (OperatingSystem.IsWindows()) return;
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserExecute | UnixFileMode.UserWrite, File.GetUnixFileMode(Path.Combine(home.Folder, "notes")));
        Assert.Equal(Path.Combine(home.Root, "nowhere"), new DirectoryInfo(Path.Combine(home.Folder, "linked")).LinkTarget);
    }

    [Fact]
    public async Task A_failed_update_of_an_imported_runner_restores_its_folder()
    {
        using var home = new Home();
        File.WriteAllText(Path.Combine(home.Folder, "keep.txt"), "mine");
        await home.ImportAsync();
        string[] before = [.. Directory.EnumerateFileSystemEntries(home.Folder, "*", SearchOption.AllDirectories).Order()];
        var manager = new RunnerManager(home.Config, new RunnerManagerTests.Downloader(), new RunnerManagerTests.Registrar(), new RunnerManagerTests.GitHub(), new RunnerManagerTests.Hooks { FailRefresh = true }, home.Locks, home.Paths);
        await Assert.ThrowsAnyAsync<Exception>(() => manager.UpdateAsync("office-pc", cancellationToken: Token));
        Assert.Equal(before, Directory.EnumerateFileSystemEntries(home.Folder, "*", SearchOption.AllDirectories).Order());
        Assert.Equal("mine", File.ReadAllText(Path.Combine(home.Folder, "keep.txt")));
    }

    [Fact]
    public async Task Removal_works_after_the_state_folder_was_deleted()
    {
        using var home = new Home();
        await home.ImportAsync();
        Directory.Delete(home.Paths.StateDirectory, true);
        var manager = new RunnerManager(home.Config, new RunnerManagerTests.Downloader(), new RunnerManagerTests.Registrar { FileRegistration = true }, new RunnerManagerTests.GitHub(), home.Hooks, home.Locks, home.Paths);
        await manager.RemoveAsync("office-pc", null, false, cancellationToken: Token);
        Assert.Empty((await home.Config.LoadAsync(Token)).Runners);
        Assert.True(File.Exists(home.Listener));
        Assert.Empty(File.ReadAllLines(Path.Combine(home.Folder, ".env")));
    }

    [Fact]
    public async Task Hooks_are_read_like_the_runner_reads_them()
    {
        using var home = new Home();
        string environment = Path.Combine(home.Folder, ".env");
        File.WriteAllLines(environment, ["ACTIONS_RUNNER_HOOK_JOB_STARTED=", "ACTIONS_RUNNER_HOOK_JOB_COMPLETED=/old.sh", "ACTIONS_RUNNER_HOOK_JOB_COMPLETED=/new.sh"]);
        var hooks = new HookManager(home.Paths, new RunnerManagerTests.Policies(), environment: _ => "/environment.sh");
        var importer = new RunnerImporter(home.Config, hooks, home.Locks, _ => false);
        ImportResult result = await importer.ImportAsync(Home.Request(await importer.InspectAsync(home.Folder, Token)), Token);
        string folder = Path.Combine(home.Paths.HooksDirectory, "office-pc");
        string started = File.ReadAllText(Assert.Single(Directory.EnumerateFiles(folder, "job-started*")));
        string completed = File.ReadAllText(Assert.Single(Directory.EnumerateFiles(folder, "job-completed*")));
        Assert.DoesNotContain("chained hook", started);
        Assert.DoesNotContain("/environment.sh", started);
        Assert.Contains("/new.sh", completed);
        Assert.DoesNotContain("/old.sh", completed);
        await hooks.UninstallAsync(result.Profile, Token);
        Assert.Equal(["ACTIONS_RUNNER_HOOK_JOB_STARTED=", "ACTIONS_RUNNER_HOOK_JOB_COMPLETED=/new.sh"], File.ReadAllLines(environment));
    }

    [Fact]
    public async Task Hooks_from_the_environment_are_chained_and_not_left_in_the_runner_settings()
    {
        using var home = new Home();
        var hooks = new HookManager(home.Paths, new RunnerManagerTests.Policies(), environment: name => name == "ACTIONS_RUNNER_HOOK_JOB_STARTED" ? "/opt/policy.sh" : null);
        var importer = new RunnerImporter(home.Config, hooks, home.Locks, _ => false);
        ImportResult result = await importer.ImportAsync(Home.Request(await importer.InspectAsync(home.Folder, Token)), Token);
        Assert.True(result.Hooks.ChainsExistingHooks);
        string script = Assert.Single(Directory.EnumerateFiles(Path.Combine(home.Paths.HooksDirectory, "office-pc"), "job-started*"));
        Assert.Contains("/opt/policy.sh", File.ReadAllText(script));
        await hooks.UninstallAsync(result.Profile, Token);
        Assert.DoesNotContain(File.ReadAllLines(Path.Combine(home.Folder, ".env")), line => line.StartsWith("ACTIONS_RUNNER_HOOK", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Organization_group_ephemeral_mode_and_server_are_read()
    {
        using var home = new Home();
        home.Write("""{"AgentName":"org","GitHubUrl":"https://ghe.example.test:8443/octo","WorkFolder":"/work","PoolName":"Build","Ephemeral":true}""", bom: true);
        InstalledRunner found = await home.Importer.InspectAsync(home.Folder, Token);
        Assert.Equal("Build", found.RunnerGroup);
        Assert.True(found.Ephemeral);
        Assert.Null(found.AgentId);
        Assert.Equal(new(RunnerScope.Organization, "octo", "https://ghe.example.test:8443"), RegistrationTarget.Parse(found.RegistrationUrl!));
    }

    [Theory]
    [InlineData("https://github.com/enterprises/octo", "Enterprise")]
    [InlineData("https://github.com", "repository or organization URL")]
    [InlineData("https://github.com/a/b/c", "repository or organization URL")]
    [InlineData("https://user:secret@github.com/a/b", "repository or organization URL")]
    [InlineData("octo/api", "repository or organization URL")]
    public void Unsupported_registration_addresses_are_refused(string url, string expected)
    {
        var error = Assert.Throws<BuildPaneException>(() => RegistrationTarget.Parse(url));
        Assert.Contains(expected, error.Message);
        Assert.DoesNotContain("secret", error.Message);
    }

    [Theory]
    [InlineData("{ \"agentName\": ")]
    [InlineData("[]")]
    [InlineData("")]
    public async Task Damaged_settings_are_explained(string json)
    {
        using var home = new Home();
        home.Write(json);
        Assert.Contains("damaged", (await home.RefusedAsync()).Message);
    }

    [Fact]
    public async Task Values_that_cannot_be_used_count_as_unread()
    {
        using var home = new Home();
        home.Write("""{"agentId":"23","agentName":7,"gitHubUrl":null,"workFolder":" ","poolName":"\ud800"}""");
        Assert.Equal(new InstalledRunner { Directory = home.Folder }, await home.Importer.InspectAsync(home.Folder, Token));
    }

    [Fact]
    public async Task Folders_without_a_registered_runner_are_refused()
    {
        using var home = new Home();
        File.Delete(Path.Combine(home.Folder, ".runner"));
        Assert.Contains("not registered", (await home.RefusedAsync()).Message);
        File.Delete(home.Listener);
        Assert.Contains("No GitHub Actions runner", (await home.RefusedAsync()).Message);
        Directory.Delete(home.Folder, true);
        Assert.Contains("does not exist", (await home.RefusedAsync()).Message);
    }

    [Fact]
    public async Task Folders_with_whitespace_are_refused_with_the_reason()
    {
        using var home = new Home("my runner");
        Assert.Contains("breaks bash steps", (await home.RefusedAsync()).Message);
    }

    [Fact]
    public async Task A_service_is_refused_with_the_steps_to_remove_it()
    {
        using var home = new Home();
        File.WriteAllText(Path.Combine(home.Folder, ".service"), "actions.runner.octo-api.OFFICE-PC\n");
        string message = (await home.RefusedAsync()).Message;
        Assert.Contains("actions.runner.octo-api.OFFICE-PC", message);
        Assert.Contains(OperatingSystem.IsWindows() ? "sc.exe delete 'actions.runner.octo-api.OFFICE-PC'" : "./svc.sh uninstall", message);
    }

    [Fact]
    public async Task A_running_or_supervised_runner_is_refused()
    {
        using var home = new Home();
        home.Running = true;
        Assert.Contains("is running", (await home.RefusedAsync()).Message);
        home.Running = false;
        using IDisposable? lease = new SupervisorLock(new AppPaths(home.Root + "-other"), Path.Combine(home.Root, "locks"))
            .TryAcquireRunner(new() { Id = "x", Name = "x", Scope = RunnerScope.Repository, Target = "o/r", InstallDirectory = home.Folder });
        Assert.NotNull(lease);
        Assert.Contains("is running", (await home.RefusedAsync()).Message);
    }

    [Fact]
    public async Task A_folder_is_imported_once_and_equal_names_get_different_ids()
    {
        using var home = new Home();
        await home.ImportAsync();
        Assert.Contains("already manages this folder as runner 'office-pc'", (await home.RefusedAsync()).Message);
        Assert.Equal("office-pc-api", RunnerImporter.Id("OFFICE-PC", "octo/api", new HashSet<string> { "office-pc" }));
        Assert.Equal("office-pc-api-2", RunnerImporter.Id("OFFICE-PC", "octo/api", new HashSet<string> { "office-pc", "office-pc-api" }));
        Assert.Equal("runner", RunnerImporter.Id("日本", "octo/api", new HashSet<string>()));
    }

    [Fact]
    public async Task An_unusable_work_folder_or_a_failed_save_changes_nothing()
    {
        using var home = new Home();
        string environment = Path.Combine(home.Folder, ".env");
        File.WriteAllText(environment, "ACTIONS_RUNNER_HOOK_JOB_STARTED=/mine.sh\n");
        InstalledRunner found = await home.Importer.InspectAsync(home.Folder, Token);
        var error = await Assert.ThrowsAsync<BuildPaneException>(() => home.Importer.ImportAsync(Home.Request(found) with { WorkDirectory = "my work" }, Token));
        Assert.Contains("Work directory must not contain whitespace", error.Message);
        Assert.Equal("ACTIONS_RUNNER_HOOK_JOB_STARTED=/mine.sh\n", File.ReadAllText(environment));

        var failing = new RunnerImporter(new ReadOnlyConfig(home.Config), home.Hooks, home.Locks, _ => false);
        await Assert.ThrowsAsync<BuildPaneException>(() => failing.ImportAsync(Home.Request(found), Token));
        Assert.Equal(["ACTIONS_RUNNER_HOOK_JOB_STARTED=/mine.sh"], File.ReadAllLines(environment));
        Assert.Empty((await home.Config.LoadAsync(Token)).Runners);
    }

    private sealed class ReadOnlyConfig(IConfigStore inner) : IConfigStore
    {
        public Task<BuildPaneConfig> LoadAsync(CancellationToken cancellationToken = default) => inner.LoadAsync(cancellationToken);
        public Task<BuildPaneConfig> UpdateAsync(Func<BuildPaneConfig, BuildPaneConfig> update, CancellationToken cancellationToken = default) => throw new BuildPaneException("read only");
    }

    private sealed class Home : IDisposable
    {
        internal string Root { get; } = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        internal string Folder { get; }
        internal string Listener { get; }
        internal bool Running { get; set; }
        internal AppPaths Paths { get; }
        internal JsonConfigStore Config { get; }
        internal HookManager Hooks { get; }
        internal SupervisorLock Locks { get; }
        internal RunnerImporter Importer { get; }

        internal Home(string folder = "mine")
        {
            Paths = new(Path.Combine(Root, "home"));
            Config = new(Paths);
            Hooks = new(Paths, new RunnerManagerTests.Policies());
            Locks = new(Paths, Path.Combine(Root, "locks"));
            Importer = new(Config, Hooks, Locks, _ => Running);
            Folder = Path.Combine(Root, folder);
            Listener = Path.Combine(Folder, "bin", OperatingSystem.IsWindows() ? "Runner.Listener.exe" : "Runner.Listener");
            Directory.CreateDirectory(Path.GetDirectoryName(Listener)!);
            File.WriteAllText(Listener, "");
            Write(Settings);
        }

        internal void Write(string json, bool bom = false) => File.WriteAllText(Path.Combine(Folder, ".runner"), json, new System.Text.UTF8Encoding(bom));

        internal static ImportRunnerRequest Request(InstalledRunner found) => new()
        {
            Directory = found.Directory, Name = found.Name!, Registration = RegistrationTarget.Parse(found.RegistrationUrl!), WorkDirectory = found.WorkDirectory!,
        };

        internal async Task<ImportResult> ImportAsync() => await Importer.ImportAsync(Request(await Importer.InspectAsync(Folder, Token)), Token);
        internal Task<BuildPaneException> RefusedAsync() => Assert.ThrowsAsync<BuildPaneException>(() => Importer.InspectAsync(Folder, Token));
        public void Dispose() { if (Directory.Exists(Root)) Directory.Delete(Root, true); }
    }
}
