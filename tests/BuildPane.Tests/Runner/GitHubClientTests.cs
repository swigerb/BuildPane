using System.Net;
using BuildPane.Core.Abstractions;
using BuildPane.Core.Models;
using BuildPane.Core.Redaction;
using BuildPane.Runner.GitHub;

namespace BuildPane.Tests.Runner;

public sealed class GitHubClientTests
{
    [Fact]
    public async Task Anonymous_visibility_sends_a_user_agent_and_detects_public_repositories()
    {
        using var handler = new Handler(HttpStatusCode.OK, """{"private":false}""");
        using var http = new HttpClient(handler);
        var client = new GitHubClient(new Processes(), http, new SecretRedactor());
        Assert.Equal(RepositoryVisibility.Public, await client.GetVisibilityAsync("actions/runner", "https://github.com", TestContext.Current.CancellationToken));
        Assert.False(string.IsNullOrWhiteSpace(handler.UserAgent));
        Assert.Contains("BuildPane", handler.UserAgent);
    }

    [Fact]
    public async Task Anonymous_repository_visibility_is_unknown_when_private()
    {
        using var http = new HttpClient(new Handler());
        var client = new GitHubClient(new Processes(), http, new SecretRedactor());
        Assert.Equal(RepositoryVisibility.Unknown, await client.GetVisibilityAsync("o/r", "https://github.com", TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<RegistrationTokenRequiredException>(() => client.CreateRunnerTokenAsync(RunnerTokenKind.Registration, RunnerScope.Repository, "o/r", "https://github.com", TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Anonymous_fallback_finds_public_visibility_when_authenticated_cli_never_returns()
    {
        using var handler = new Handler(HttpStatusCode.OK, """{"private":false}""");
        using var http = new HttpClient(handler);
        var processes = new Processes { Authenticated = true, HoldVisibility = true };
        var client = new GitHubClient(processes, http, new SecretRedactor());
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(4));
        Assert.Equal(RepositoryVisibility.Public, await client.GetVisibilityAsync("o/r", "https://github.com", timeout.Token));
        Assert.True(processes.VisibilityRequested);
        timeout.Cancel();
    }

    private sealed class Handler(HttpStatusCode status = HttpStatusCode.NotFound, string body = "") : HttpMessageHandler
    {
        public string? UserAgent { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            UserAgent = request.Headers.UserAgent.ToString();
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body) });
        }
    }

    private sealed class Processes : IProcessRunner
    {
        public bool Authenticated { get; init; }
        public bool HoldVisibility { get; init; }
        public bool VisibilityRequested { get; private set; }
        public async Task<ProcessResult> RunAsync(ProcessSpec spec, TimeSpan timeout, CancellationToken cancellationToken = default)
        {
            if (spec.Arguments[0] == "auth") return new(Authenticated ? 0 : 1, "", "");
            VisibilityRequested = true;
            if (HoldVisibility) await Task.Delay(Timeout.Infinite, cancellationToken);
            return new(1, "", "");
        }
        public IManagedProcess Start(ProcessSpec spec) => throw new NotSupportedException();
        public int StartDetached(ProcessSpec spec) => throw new NotSupportedException();
    }
}
