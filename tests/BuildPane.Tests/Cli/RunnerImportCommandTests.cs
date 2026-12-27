using BuildPane.Cli.Commands;
using BuildPane.Cli.Composition;
using BuildPane.Core.Abstractions;
using BuildPane.Core.Models;
using Microsoft.Extensions.DependencyInjection;
using Spectre.Console;
using Spectre.Console.Cli.Testing;
using Spectre.Console.Testing;

namespace BuildPane.Tests.Cli;

public sealed class RunnerImportCommandTests
{
    private static readonly InstalledRunner Complete = new()
    {
        Directory = "/runner", AgentId = 23, Name = "office", RegistrationUrl = "https://github.com/octo/api", WorkDirectory = "_work",
    };

    [Fact]
    public async Task Settings_and_labels_from_github_need_no_options()
    {
        var setup = new Setup(Complete) { GitHub = { Labels = ["gpu"], Visibility = RepositoryVisibility.Public } };
        Assert.Equal(0, await setup.RunAsync("/runner"));
        Assert.Equal("office", setup.Importer.Request!.Name);
        Assert.Equal(new(RunnerScope.Repository, "octo/api", "https://github.com"), setup.Importer.Request.Registration);
        Assert.Equal(["gpu"], setup.Importer.Request.Labels);
        Assert.Equal(23, setup.GitHub.RunnerId);
        Assert.Contains("Imported office", setup.Console.Output);
        Assert.Contains("gpu", setup.Console.Output);
        Assert.Contains("SECURITY WARNING", setup.Errors.ToString());
    }

    [Fact]
    public async Task Without_a_terminal_everything_unread_is_named_with_its_option()
    {
        var setup = new Setup(new() { Directory = "/runner" });
        Assert.Equal(1, await setup.RunAsync("/runner"));
        string error = setup.Errors.ToString();
        Assert.Contains("--name", error);
        Assert.Contains("--url", error);
        Assert.Contains("--work-directory", error);
        Assert.Contains("--labels", error);
        Assert.Null(setup.Importer.Request);
    }

    [Fact]
    public async Task Options_fill_only_what_could_not_be_read()
    {
        var setup = new Setup(Complete with { WorkDirectory = null });
        Assert.Equal(0, await setup.RunAsync("/runner", "--name", "other", "--work-directory", "work", "--labels", ""));
        Assert.Equal(("office", "work"), (setup.Importer.Request!.Name, setup.Importer.Request.WorkDirectory));
        Assert.Empty(setup.Importer.Request.Labels);
        Assert.Null(setup.GitHub.RunnerId);
    }

    [Fact]
    public async Task A_terminal_asks_for_what_could_not_be_read()
    {
        var setup = new Setup(Complete with { Name = null });
        setup.Console.Interactive();
        setup.Console.Input.PushTextWithEnter("typed");
        setup.Console.Input.PushTextWithEnter("one, two");
        Assert.Equal(0, await setup.RunAsync("/runner"));
        Assert.Equal("typed", setup.Importer.Request!.Name);
        Assert.Equal(["one", "two"], setup.Importer.Request.Labels);
    }

    private sealed class Setup(InstalledRunner found)
    {
        internal TestConsole Console { get; } = new();
        internal StringWriter Errors { get; } = new();
        internal FakeImporter Importer { get; } = new(found);
        internal FakeGitHub GitHub { get; } = new();

        internal async Task<int> RunAsync(params string[] arguments)
        {
            var services = new ServiceCollection().AddBuildPane();
            services.AddSingleton<IAnsiConsole>(Console);
            services.AddSingleton(new CommandOutput(Console, Errors, new StringReader(""), true));
            services.AddSingleton<IRunnerImporter>(Importer);
            services.AddSingleton<IGitHubClient>(GitHub);
            services.AddSingleton<ISupervisorLock>(new FreeLock());
            var tester = new CommandAppTester(new TypeRegistrar(services), new CommandAppTesterSettings(), Console);
            tester.Configure(CommandConfiguration.Configure);
            return (await tester.RunAsync(["runner", "import", .. arguments], TestContext.Current.CancellationToken)).ExitCode;
        }
    }

    private sealed class FakeImporter(InstalledRunner found) : IRunnerImporter
    {
        internal ImportRunnerRequest? Request { get; private set; }
        public Task<InstalledRunner> InspectAsync(string directory, CancellationToken cancellationToken = default) => Task.FromResult(found);
        public Task<ImportResult> ImportAsync(ImportRunnerRequest request, CancellationToken cancellationToken = default)
        {
            Request = request;
            return Task.FromResult(new ImportResult(new()
            {
                Id = request.Name, Name = request.Name, Scope = request.Registration.Scope, Target = request.Registration.Target,
                InstallDirectory = request.Directory, Labels = request.Labels,
            }, new(HookInstallState.Installed)));
        }
    }

    private sealed class FakeGitHub : IGitHubClient
    {
        internal IReadOnlyList<string>? Labels { get; set; }
        internal RepositoryVisibility Visibility { get; set; } = RepositoryVisibility.Private;
        internal long? RunnerId { get; private set; }
        public Task<GitHubCliStatus> GetCliStatusAsync(string gitHubUrl, CancellationToken cancellationToken = default) => Task.FromResult(GitHubCliStatus.Authenticated);
        public Task<SecretValue> CreateRunnerTokenAsync(RunnerTokenKind kind, RunnerScope scope, string target, string gitHubUrl, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<RepositoryVisibility> GetVisibilityAsync(string repository, string gitHubUrl, CancellationToken cancellationToken = default) => Task.FromResult(Visibility);
        public Task<IReadOnlyList<string>?> GetRunnerLabelsAsync(RunnerScope scope, string target, string gitHubUrl, long runnerId, CancellationToken cancellationToken = default)
        { RunnerId = runnerId; return Task.FromResult(Labels); }
    }

    private sealed class FreeLock : ISupervisorLock
    {
        public IDisposable? TryAcquire() => null;
        public IDisposable? TryAcquireRunner(RunnerProfile profile) => null;
        public bool IsHeld() => false;
    }
}
