using System.Text.Json;
using BuildPane.Cli.Commands;
using BuildPane.Core.Abstractions;
using BuildPane.Core.Models;
using Microsoft.Extensions.DependencyInjection;
using Spectre.Console.Testing;

namespace BuildPane.Tests.Cli;

public sealed partial class CommandTests
{
    [Fact]
    public async Task Runner_add_makes_several_numbered_runners()
    {
        using var setup = new Setup();
        setup.GitHub.Visibility = RepositoryVisibility.Private;
        setup.Config.Configuration = new() { Runners = [new() { Id = "api-2", Name = "api-2", Scope = RunnerScope.Repository, Target = "me/api", InstallDirectory = "/r" }] };
        Assert.Equal(0, await RunAsync(setup, "runner", "add", "--repo", "me/api", "--count", "3", "--labels", "gpu", "--token-stdin"));
        Assert.Equal(["api-1", "api-3", "api-4"], setup.Manager.Requests.Select(request => request.Name));
        Assert.All(setup.Manager.Requests, request => Assert.Equal(("me/api", "gpu", "private-token"), (request.Target, string.Join(',', request.Labels), request.RegistrationToken!.Reveal())));
        Assert.Contains("3 of 3 runners added", setup.Console.Output);
        Assert.Equal(1, setup.GitHub.VisibilityCalls);
    }

    [Fact]
    public async Task Runner_add_takes_several_repositories_and_keeps_what_worked()
    {
        using var setup = new Setup();
        setup.GitHub.Visibility = RepositoryVisibility.Private;
        setup.Manager.Failing = request => request.Target switch { "me/bad" => new BuildPaneException("No permission."), "me/net" => new HttpRequestException("offline"), _ => null };
        Assert.Equal(1, await RunAsync(setup, "runner", "add", "--repo", "me/api", "--repo", "me/bad", "--repo", "me/public", "--repo", "me/net", "--repo", "other/api", "--repo", "ME/API"));
        Assert.Equal([("api", "me/api"), ("other-api", "other/api")], setup.Manager.Requests.Select(request => (request.Name, request.Target)));
        string errors = setup.Errors.ToString();
        Assert.Contains("Could not add bad for me/bad: No permission.", errors);
        Assert.Contains("Could not add net for me/net: offline", errors);
        Assert.Contains("Not added to me/public: SECURITY WARNING", errors);
        Assert.Contains("2 of 5 runners added", setup.Console.Output);
    }

    [Fact]
    public async Task Each_public_repository_is_confirmed_before_anything_is_added()
    {
        using var setup = new Setup();
        setup.GitHub.Visibility = RepositoryVisibility.Private;
        setup.Console.Interactive();
        setup.Console.Input.PushTextWithEnter("n");
        setup.Console.Input.PushTextWithEnter("y");
        setup.Manager.Failing = _ => { Assert.Equal(2, setup.Console.Output.Split("Continue?").Length - 1); return null; };
        Assert.Equal(1, await RunAsync(setup, "runner", "add", "--repo", "a/public", "--repo", "b/public"));
        Assert.Equal("b/public", Assert.Single(setup.Manager.Requests).Target);

        using var allowed = new Setup();
        Assert.Equal(0, await RunAsync(allowed, "runner", "add", "--repo", "a/public", "--count", "2", "--allow-public"));
        Assert.Contains("SECURITY WARNING", allowed.Errors.ToString());
    }

    [Theory]
    [InlineData("--count must be between", "--repo", "me/api", "--count", "0")]
    [InlineData("--count must be between", "--repo", "me/api", "--count", "51")]
    [InlineData("--directory is for one runner", "--repo", "me/api", "--count", "2", "--directory", "/r")]
    [InlineData("only valid for one repository", "--repo", "me/api", "--repo", "me/web", "--token-stdin")]
    [InlineData("either --org or --repo", "--repo", "me/api", "--org", "me", "--count", "2")]
    [InlineData("A repository (owner/repo) or organization is required", "--count", "2")]
    public async Task Runner_add_refuses_options_that_do_not_fit_several_runners(string message, params string[] options)
    {
        using var setup = new Setup();
        Assert.Equal(1, await RunAsync(setup, ["runner", "add", .. options]));
        Assert.Contains(message, setup.Errors.ToString());
        Assert.Null(setup.Manager.Request);
    }

    [Theory]
    [InlineData("me/api", false, 1, null, "", "api")]
    [InlineData("me/api", true, 1, "pc", "", "pc-api")]
    [InlineData("me/api", true, 2, "pc", "pc-api-1", "pc-api-2,pc-api-3")]
    [InlineData("me/api", true, 1, null, "api", "me-api")]
    [InlineData("me/api", true, 1, null, "api,me-api", "api-1")]
    [InlineData("org", false, 2, null, "", "org-1,org-2")]
    public void Names_never_collide(string target, bool several, int count, string? name, string used, string expected) =>
        Assert.Equal(expected, string.Join(',', RunnerBatch.Names(target, several, count, name, [.. used.Split(',')])));

    [Fact]
    public async Task Discover_lists_repositories_and_adds_the_picked_ones()
    {
        using var setup = new Setup();
        setup.GitHub.Visibility = RepositoryVisibility.Private;
        setup.Services.AddSingleton<IRepositoryDiscovery>(new Discovery(new([Found("owner/repo", "self-hosted"), Found("me/api", "self-hosted", "GPU", "windows", "x64", "a&b"), Found("me/web", "self-hosted"), Found("org/app") with { CanAdminister = false }], 40, true)));

        Assert.Equal(0, await RunAsync(setup, "runner", "discover", "--json"));
        using (JsonDocument json = JsonDocument.Parse(setup.Console.Output))
        {
            Assert.Equal("configured", json.RootElement[0].GetProperty("runners")[0].GetString());
            Assert.Equal(0, json.RootElement[1].GetProperty("runners").GetArrayLength());
            Assert.False(json.RootElement[3].GetProperty("canAdminister").GetBoolean());
        }
        Assert.Contains("Only 40 repositories were checked", setup.Errors.ToString());

        setup.Console.Interactive().Width(160);
        // The first entry that can be picked is me/api: the others have a runner, or need an administrator.
        setup.Console.Input.PushKey(ConsoleKey.Spacebar);
        setup.Console.Input.PushKey(ConsoleKey.Enter);
        setup.Console.Input.PushTextWithEnter("y");
        Assert.Equal(0, await RunAsync(setup, "runner", "discover"));
        AddRunnerRequest request = Assert.Single(setup.Manager.Requests);
        Assert.Equal(("api", "me/api", "GPU"), (request.Name, request.Target, string.Join(',', request.Labels)));
        Assert.Contains("needs an administrator", setup.Console.Output);

        setup.Console.Input.PushKey(ConsoleKey.Enter);
        Assert.Equal(0, await RunAsync(setup, "runner", "discover"));
        Assert.Single(setup.Manager.Requests);
    }

    [Fact]
    public async Task Discover_without_a_terminal_or_results_only_reports()
    {
        using var setup = new Setup();
        setup.Services.AddSingleton<IRepositoryDiscovery>(new Discovery(new([Found("me/api", "self-hosted")], 1, false, "GitHub's request limit is used up.")));
        Assert.Equal(1, await RunAsync(setup, "runner", "discover"));
        Assert.Contains("me/api", setup.Console.Output);
        Assert.Contains("runner add --repo", setup.Console.Output);
        Assert.Contains("request limit", setup.Errors.ToString());
        Assert.Null(setup.Manager.Request);

        using var none = new Setup();
        none.Services.AddSingleton<IRepositoryDiscovery>(new Discovery(new([], 7, false)));
        Assert.Equal(0, await RunAsync(none, "runner", "discover"));
        Assert.Contains("None of the 7 repositories", none.Console.Output);
    }

    private static async Task<int> RunAsync(Setup setup, params string[] arguments) => (await setup.Tester.RunAsync(arguments, TestContext.Current.CancellationToken)).ExitCode;

    private static DiscoveredRepository Found(string name, params string[] labels)
    {
        Assert.True(GitHubRepository.TryParse(name, out GitHubRepository? repository));
        return new(repository, RepositoryVisibility.Private, true, SelfHostedUse.Yes, labels);
    }

    private sealed class Discovery(DiscoveryResult result) : IRepositoryDiscovery
    {
        public Task<DiscoveryResult> FindAsync(string gitHubUrl, int limit, CancellationToken cancellationToken = default) => Task.FromResult(result);
    }
}
