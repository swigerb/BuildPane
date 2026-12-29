using BuildPane.Cli.Commands;
using BuildPane.Cli.Composition;
using BuildPane.Core.Abstractions;
using BuildPane.Core.Configuration;
using BuildPane.Core.Models;
using Microsoft.Extensions.DependencyInjection;
using Spectre.Console;
using Spectre.Console.Cli;
using Spectre.Console.Cli.Testing;
using Spectre.Console.Testing;

namespace BuildPane.Tests.Cli;

public sealed class CommandRevisionTests
{
    [Fact]
    public async Task Stats_escapes_hook_repository_text_and_shows_repository_averages_and_minutes()
    {
        var setup = new Setup();
        setup.History.Summary = new() { TotalRuns = 2, Repositories = [new("octo/[red]repo[/]", 2, 1, 1, TimeSpan.FromSeconds(90), 3.5m)] };
        var result = await setup.Tester.RunAsync(["stats"], TestContext.Current.CancellationToken);
        Assert.Equal(0, result.ExitCode);
        Assert.Contains("octo/[red]repo[/]", setup.Console.Output);
        Assert.Contains("90s", setup.Console.Output);
        Assert.Contains("3.5", setup.Console.Output);
    }

    [Theory]
    [InlineData("stop", "--forse")]
    [InlineData("runner", "add", "--ephemral")]
    public async Task Unknown_options_are_rejected(params string[] args)
    {
        var setup = new Setup();
        var error = await Assert.ThrowsAsync<CommandParseException>(() => setup.Tester.RunAsync(args, TestContext.Current.CancellationToken));
        Assert.Contains(args[^1].TrimStart('-'), error.Message);
    }

    [Fact]
    public async Task Init_asks_for_labels_and_reprompts_for_whitespace_directory()
    {
        var setup = new Setup();
        setup.Console.Interactive();
        foreach (string answer in new[] { "n", "owner/repo", "demo", "good-path", "n", "one,two", "n", "n" })
            setup.Console.Input.PushTextWithEnter(answer);
        var result = await setup.Tester.RunAsync(["init", "--directory", "bad path"], TestContext.Current.CancellationToken);
        Assert.Equal(0, result.ExitCode);
        Assert.Equal(["one", "two"], setup.Manager.Request!.Labels);
        Assert.Equal(Path.GetFullPath("good-path"), setup.Manager.Request.InstallDirectory);
        Assert.Contains("whitespace", setup.Console.Output);
    }

    [Fact]
    public async Task Default_add_leaves_ownership_to_the_manager_and_relative_add_is_absolute()
    {
        var setup = new Setup();
        Assert.Equal(0, (await setup.Tester.RunAsync(["runner", "add", "--repo", "owner/repo"], TestContext.Current.CancellationToken)).ExitCode);
        Assert.Null(setup.Manager.Request!.InstallDirectory);
        Assert.Equal(0, (await setup.Tester.RunAsync(["runner", "add", "--repo", "owner/repo", "--directory", "relative-runner"], TestContext.Current.CancellationToken)).ExitCode);
        Assert.Equal(Path.GetFullPath("relative-runner"), setup.Manager.Request!.InstallDirectory);
    }

    [Fact]
    public async Task Runner_add_rejects_whitespace_directory_before_downloading()
    {
        var setup = new Setup();
        var result = await setup.Tester.RunAsync(["runner", "add", "--repo", "owner/repo", "--directory", "bad path"], TestContext.Current.CancellationToken);
        Assert.Equal(1, result.ExitCode);
        Assert.Contains("whitespace", setup.Errors.ToString());
        Assert.Null(setup.Manager.Request);
    }

    [Theory]
    [InlineData("init")]
    [InlineData("add")]
    [InlineData("update")]
    public async Task Provisioning_commands_forward_progress_to_plain_output(string command)
    {
        var setup = new Setup();
        setup.Manager.Report = true;
        string[] args = command == "init" ? ["init", "--repo", "owner/repo"] : command == "add" ? ["runner", "add", "--repo", "owner/repo"] : ["runner", "update", "demo"];
        var result = await setup.Tester.RunAsync(args, TestContext.Current.CancellationToken);
        Assert.Equal(0, result.ExitCode);
        Assert.Contains("Downloading", setup.Console.Output);
        Assert.Contains("4/8", setup.Console.Output);
    }

    [Fact]
    public async Task Interactive_download_shows_known_percentage()
    {
        var setup = new Setup();
        setup.Console.Interactive().EmitAnsiSequences();
        setup.Console.Input.PushTextWithEnter("n");
        setup.Manager.Report = true;
        var result = await setup.Tester.RunAsync(["runner", "add", "--repo", "owner/repo"], TestContext.Current.CancellationToken);
        Assert.Equal(0, result.ExitCode);
        Assert.Contains("50%", setup.Console.Output);
    }

    private sealed class Setup
    {
        public TestConsole Console { get; } = new();
        public StringWriter Errors { get; } = new();
        public Manager Manager { get; } = new();
        public History History { get; } = new();
        public CommandAppTester Tester { get; }
        public Setup()
        {
            var services = new ServiceCollection().AddBuildPane();
            services.AddSingleton<IAnsiConsole>(Console);
            services.AddSingleton(new CommandOutput(Console, Errors, new StringReader(""), true));
            services.AddSingleton<IRunnerManager>(Manager);
            services.AddSingleton<IGitHubClient>(new GitHub());
            services.AddSingleton<IRunHistoryStore>(History);
            services.AddSingleton<IStartupManager>(new Startup());
            services.AddSingleton<IAppPaths>(new AppPaths(Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"))));
            services.AddSingleton<IRunnerBridge>(new Bridge());
            Tester = new(new TypeRegistrar(services), console: Console);
            Tester.SetDefaultCommand<WatchCommand>();
            Tester.Configure(config => { CommandConfiguration.Configure(config); config.PropagateExceptions(); });
        }
    }

    private sealed class Manager : IRunnerManager
    {
        public AddRunnerRequest? Request { get; private set; }
        public bool Report { get; set; }
        public async Task<ProvisioningResult> AddAsync(AddRunnerRequest request, IProgress<ProvisioningProgress>? progress = null, CancellationToken cancellationToken = default)
        {
            Request = request;
            if (Report) { progress?.Report(new(ProvisioningStage.Downloading, new(4, 8))); await Task.Delay(300, cancellationToken); }
            return new ProvisioningResult(new() { Id = request.Name, Name = request.Name, Scope = request.Scope, Target = request.Target, InstallDirectory = "safe" }, "1", new(HookInstallState.Installed));
        }
        public Task RemoveAsync(string runnerId, SecretValue? removalToken, bool localOnly, StopMode mode = StopMode.Drain, Action? waiting = null, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<string> UpdateAsync(string runnerId, IProgress<ProvisioningProgress>? progress = null, CancellationToken cancellationToken = default)
        {
            if (Report) progress?.Report(new(ProvisioningStage.Downloading, new(4, 8)));
            return Task.FromResult("1");
        }
    }

    private sealed class History : IRunHistoryStore
    {
        public RunHistorySummary Summary { get; set; } = new();
        public Task SaveAsync(JobExecution job, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<IReadOnlyList<JobExecution>> QueryAsync(RunHistoryQuery query, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<JobExecution>>([]);
        public Task<RunHistorySummary> SummarizeAsync(RunHistoryQuery query, CancellationToken cancellationToken = default) => Task.FromResult(Summary);
        public Task<TimeSpan?> AverageDurationAsync(string repository, string workflow, string jobKey, string jobName, CancellationToken cancellationToken = default) => Task.FromResult<TimeSpan?>(null);
        public Task<int> PruneAsync(DateTimeOffset olderThan, CancellationToken cancellationToken = default) => Task.FromResult(0);
    }

    private sealed class GitHub : IGitHubClient
    {
        public Task<GitHubCliStatus> GetCliStatusAsync(string gitHubUrl, CancellationToken cancellationToken = default) => Task.FromResult(GitHubCliStatus.Authenticated);
        public Task<SecretValue> CreateRunnerTokenAsync(RunnerTokenKind kind, RunnerScope scope, string target, string gitHubUrl, CancellationToken cancellationToken = default) => Task.FromResult(new SecretValue("test"));
        public Task<RepositoryVisibility> GetVisibilityAsync(string repository, string gitHubUrl, CancellationToken cancellationToken = default) => Task.FromResult(RepositoryVisibility.Private);
    }

    private sealed class Startup : IStartupManager
    {
        public IReadOnlyList<StartupMode> SupportedModes => [StartupMode.Background, StartupMode.Interactive];
        public Task EnableAsync(StartupMode mode, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task DisableAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<StartupStatus> GetStatusAsync(CancellationToken cancellationToken = default) => Task.FromResult(new StartupStatus(false, null, true));
    }

    private sealed class Bridge : IRunnerBridge
    {
        public Task ServeAsync(IDashboardSource source, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<BridgeConnection> ConnectAsync(TimeSpan timeout, CancellationToken cancellationToken = default) => Task.FromResult(new BridgeConnection(BridgeConnectStatus.NotRunning));
    }
}
