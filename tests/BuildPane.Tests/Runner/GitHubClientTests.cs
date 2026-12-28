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

    [Fact]
    public async Task Malformed_anonymous_response_does_not_discard_authenticated_visibility()
    {
        using var handler = new Handler(HttpStatusCode.OK, "{");
        using var http = new HttpClient(handler);
        var processes = new Processes { Authenticated = true, WaitForVisibility = true, Visibility = "private" };
        var client = new GitHubClient(processes, http, new SecretRedactor());
        Task<RepositoryVisibility> lookup = client.GetVisibilityAsync("o/r", "https://github.com", TestContext.Current.CancellationToken);
        await processes.VisibilityStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        await handler.Requested.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        await handler.BodyBuffered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        try
        {
            await Task.Delay(300, TestContext.Current.CancellationToken);
            Assert.False(lookup.IsCompleted);
        }
        finally { processes.ReleaseVisibility.TrySetResult(); }
        Assert.Equal(RepositoryVisibility.Private, await lookup.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData(RunnerScope.Repository, "octo/api", "repos/octo/api/actions/runners/23")]
    [InlineData(RunnerScope.Organization, "octo", "orgs/octo/actions/runners/23")]
    public async Task Runner_labels_leave_out_the_ones_github_adds(RunnerScope scope, string target, string path)
    {
        var processes = new Processes
        {
            Authenticated = true,
            Visibility = """{"id":23,"labels":[{"name":"self-hosted","type":"read-only"},{"name":"Windows","type":"read-only"},{"name":"gpu","type":"custom"}]}""",
        };
        using var client = new HttpClient(new Handler());
        IReadOnlyList<string>? labels = await new GitHubClient(processes, client, new SecretRedactor()).GetRunnerLabelsAsync(scope, target, "https://github.com", 23, TestContext.Current.CancellationToken);
        Assert.Equal(["gpu"], labels!);
        Assert.Contains(processes.LastArguments, argument => argument.EndsWith(path, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("")]
    [InlineData("not JSON")]
    [InlineData("[]")]
    [InlineData("{\"id\":23}")]
    public async Task Runner_labels_that_cannot_be_read_are_unknown(string answer)
    {
        using var client = new HttpClient(new Handler());
        var github = new GitHubClient(new Processes { Authenticated = true, Visibility = answer }, client, new SecretRedactor());
        Assert.Null(await github.GetRunnerLabelsAsync(RunnerScope.Repository, "octo/api", "https://github.com", 23, TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData(RunnerScope.Repository, "octo/api", """{"runner_version":"2.329.0","runtime_deprecates_at":"2026-09-01T00:00:00Z"}""", true, "2026-09-01")]
    [InlineData(RunnerScope.Organization, "octo", """{"runner_version":"2.329.0","registration_deprecates_at":null,"runtime_deprecates_at":null}""", true, null)]
    [InlineData(RunnerScope.Repository, "octo/api", """{"runner_version":"2.329.0"}""", false, null)]
    [InlineData(RunnerScope.Repository, "octo/api", """{"runtime_deprecates_at":"soon"}""", false, null)]
    [InlineData(RunnerScope.Repository, "octo/api", "[]", false, null)]
    [InlineData(RunnerScope.Repository, "octo/api", "", false, null)]
    public async Task The_end_of_a_runner_version_is_read_or_unknown(RunnerScope scope, string target, string answer, bool known, string? end)
    {
        var processes = new Processes { Authenticated = true, Visibility = answer };
        using var client = new HttpClient(new Handler());
        RunnerVersionSupport? support = await new GitHubClient(processes, client, new SecretRedactor()).GetRunnerVersionSupportAsync(scope, target, "https://github.com", "2.329.0", TestContext.Current.CancellationToken);
        Assert.Equal(known, support is not null);
        Assert.Equal(end, support?.EndsAt?.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture));
        Assert.Contains($"{(scope == RunnerScope.Repository ? "repos" : "orgs")}/{target}/actions/runners/deprecations/2.329.0", processes.LastArguments);
    }

    private sealed class Handler(HttpStatusCode status = HttpStatusCode.NotFound, string body = "") : HttpMessageHandler
    {
        public string? UserAgent { get; private set; }
        public TaskCompletionSource Requested { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource BodyBuffered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            UserAgent = request.Headers.UserAgent.ToString();
            Requested.TrySetResult();
            return Task.FromResult(new HttpResponseMessage(status) { Content = new ObservedContent(body, BodyBuffered) });
        }
    }

    private sealed class ObservedContent(string body, TaskCompletionSource buffered) : StringContent(body)
    {
        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            await base.SerializeToStreamAsync(stream, context);
            buffered.TrySetResult();
        }
        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
        {
            await base.SerializeToStreamAsync(stream, context, cancellationToken);
            buffered.TrySetResult();
        }
    }

    private sealed class Processes : IProcessRunner
    {
        public bool Authenticated { get; init; }
        public IReadOnlyList<string> LastArguments { get; private set; } = [];
        public bool HoldVisibility { get; init; }
        public bool WaitForVisibility { get; init; }
        public string Visibility { get; init; } = "";
        public bool VisibilityRequested { get; private set; }
        public TaskCompletionSource VisibilityStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseVisibility { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<ProcessResult> RunAsync(ProcessSpec spec, TimeSpan timeout, CancellationToken cancellationToken = default)
        {
            LastArguments = [.. spec.Arguments];
            if (spec.Arguments[0] == "auth") return new(Authenticated ? 0 : 1, "", "");
            VisibilityRequested = true;
            VisibilityStarted.TrySetResult();
            if (HoldVisibility) await Task.Delay(Timeout.Infinite, cancellationToken);
            if (WaitForVisibility) await ReleaseVisibility.Task.WaitAsync(cancellationToken);
            return new(Visibility.Length == 0 ? 1 : 0, Visibility, "");
        }
        public IManagedProcess Start(ProcessSpec spec) => throw new NotSupportedException();
        public int StartDetached(ProcessSpec spec) => throw new NotSupportedException();
    }
}
