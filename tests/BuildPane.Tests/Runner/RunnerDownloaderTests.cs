using System.Net;
using System.Security.Cryptography;
using BuildPane.Core.Abstractions;
using BuildPane.Core.Configuration;
using BuildPane.Core.Models;
using BuildPane.Runner.Distribution;
using BuildPane.Runner.GitHub;
using BuildPane.Core.Redaction;

namespace BuildPane.Tests.Runner;

public sealed class RunnerDownloaderTests
{
    private const string Hash = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
    private const string Json = """{"tag_name":"v2.0.0","assets":[{"name":"actions-runner-win-x64-2.0.0.zip","browser_download_url":"https://example.test/runner.zip","size":7,"digest":"sha256:0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef"}]}""";

    [Fact]
    public async Task Anonymous_release_succeeds_without_checking_gh_and_download_has_no_authentication()
    {
        var handler = new Handler("payload") { Release = new(HttpStatusCode.OK, Json, null) };
        using var http = new HttpClient(handler);
        var processes = new Processes { Authenticated = true, Release = Json };
        var github = new GitHubClient(processes, http, new SecretRedactor());
        string root = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        try
        {
            var downloader = new RunnerDownloader(http, new AppPaths(root), "win-x64", github);
            RunnerRelease release = await downloader.GetLatestReleaseAsync(TestContext.Current.CancellationToken);
            Assert.Equal("2.0.0", release.Version);
            Assert.Equal(Hash, release.Sha256);
            Assert.Single(handler.Requests);
            Assert.Null(handler.Requests[0].Authorization);
            Assert.Equal("https://api.github.com/repos/actions/runner/releases/latest", handler.Requests[0].Url);
            handler.Release = new(HttpStatusCode.OK, "payload", null);
            var hash = Convert.ToHexStringLower(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes("payload")));
            await downloader.DownloadAsync(release with { Sha256 = hash }, cancellationToken: TestContext.Current.CancellationToken);
            Assert.Null(handler.Requests[1].Authorization);
            Assert.Equal("https://example.test/runner.zip", handler.Requests[1].Url);
            Assert.Equal(0, processes.Calls);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden, "0", "")]
    [InlineData(HttpStatusCode.Forbidden, null, """{"message":"API rate limit exceeded"}""")]
    [InlineData(HttpStatusCode.TooManyRequests, null, "")]
    public async Task Rate_limit_falls_back_to_signed_in_gh_without_sending_a_token_to_download(HttpStatusCode status, string? remaining, string body)
    {
        var handler = new Handler("payload") { Release = new(status, body, remaining) };
        using var http = new HttpClient(handler);
        var processes = new Processes { Authenticated = true, Release = Json };
        var github = new GitHubClient(processes, http, new SecretRedactor());
        string root = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        try
        {
            var downloader = new RunnerDownloader(http, new AppPaths(root), "win-x64", github);
            RunnerRelease release = await downloader.GetLatestReleaseAsync(TestContext.Current.CancellationToken);
            Assert.Equal(Hash, release.Sha256);
            Assert.Equal(2, processes.Calls);
            Assert.Equal(["api", "--hostname", "github.com", "repos/actions/runner/releases/latest"], processes.Last!.Arguments);
            Assert.Empty(processes.Last.Environment);
            Assert.Null(handler.Requests[0].Authorization);
            var hash = Convert.ToHexStringLower(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes("payload")));
            handler.Release = new(HttpStatusCode.OK, "payload", null);
            await downloader.DownloadAsync(release with { Sha256 = hash }, cancellationToken: TestContext.Current.CancellationToken);
            Assert.Null(handler.Requests[1].Authorization);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Missing_or_failed_gh_gives_plain_rate_limit_guidance(bool available, bool authenticated)
    {
        var handler = new Handler("payload") { Release = new(HttpStatusCode.Forbidden, "API rate limit exceeded", null) };
        using var http = new HttpClient(handler);
        var processes = new Processes { Missing = !available, Authenticated = authenticated, Failure = "sensitive-token" };
        var github = new GitHubClient(processes, http, new SecretRedactor());
        var downloader = new RunnerDownloader(http, new AppPaths(Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"))), "win-x64", github);
        var failure = await Assert.ThrowsAsync<BuildPaneException>(() => downloader.GetLatestReleaseAsync(TestContext.Current.CancellationToken));
        Assert.Contains("GitHub's API rate limit", failure.Message);
        Assert.Contains("gh auth login", failure.Message);
        Assert.DoesNotContain("sensitive-token", failure.Message);
        Assert.Equal(authenticated ? 2 : 1, processes.Calls);
        if (!authenticated) Assert.Equal("auth", processes.Last!.Arguments[0]);
    }

    [Fact]
    public async Task Other_forbidden_responses_do_not_invoke_gh()
    {
        var handler = new Handler("payload") { Release = new(HttpStatusCode.Forbidden, "Access denied", null) };
        using var http = new HttpClient(handler);
        var processes = new Processes { Authenticated = true, Release = Json };
        var github = new GitHubClient(processes, http, new SecretRedactor());
        var downloader = new RunnerDownloader(http, new AppPaths(Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"))), "win-x64", github);
        await Assert.ThrowsAsync<HttpRequestException>(() => downloader.GetLatestReleaseAsync(TestContext.Current.CancellationToken));
        Assert.Equal(0, processes.Calls);
    }

    [Fact]
    public async Task Download_redirects_to_another_host_without_authentication()
    {
        var handler = new Handler("payload") { Release = new(HttpStatusCode.Forbidden, "API rate limit exceeded", null), Redirect = true };
        using var http = new HttpClient(new RedirectHandler { InnerHandler = handler });
        var processes = new Processes { Authenticated = true, Release = Json };
        var github = new GitHubClient(processes, http, new SecretRedactor());
        string root = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        try
        {
            var downloader = new RunnerDownloader(http, new AppPaths(root), "win-x64", github);
            RunnerRelease release = await downloader.GetLatestReleaseAsync(TestContext.Current.CancellationToken);
            var hash = Convert.ToHexStringLower(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes("payload")));
            await downloader.DownloadAsync(release with { Sha256 = hash }, cancellationToken: TestContext.Current.CancellationToken);
            Assert.Equal(3, handler.Requests.Count);
            Assert.Equal("https://other.test/runner.zip", handler.Requests[2].Url);
            Assert.All(handler.Requests, request => Assert.Null(request.Authorization));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Hash_mismatch_removes_partial_download_and_cache()
    {
        string root = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        try
        {
            var paths = new AppPaths(root);
            using var http = new HttpClient(new Handler("payload"));
            var downloader = new RunnerDownloader(http, paths, "win-x64");
            var release = new RunnerRelease("1", "win-x64", "runner.zip", new("https://example.test/runner.zip"), 7, new string('0', 64));
            await Assert.ThrowsAsync<BuildPaneException>(() => downloader.DownloadAsync(release, cancellationToken: TestContext.Current.CancellationToken));
            Assert.Empty(Directory.EnumerateFiles(paths.DownloadsDirectory));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Real_windows_runner_hash_and_extraction_when_explicitly_enabled()
    {
        if (Environment.GetEnvironmentVariable("BUILDPANE_REAL_DOWNLOAD") != "1") return;
        string root = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        try
        {
            using var http = new HttpClient();
            var paths = new AppPaths(root);
            var downloader = new RunnerDownloader(http, paths, "win-x64");
            RunnerRelease release = await downloader.GetLatestReleaseAsync(TestContext.Current.CancellationToken);
            string archive = await downloader.DownloadAsync(release, cancellationToken: TestContext.Current.CancellationToken);
            Assert.Equal(release.Sha256, await RunnerDownloader.HashAsync(archive, TestContext.Current.CancellationToken));
            string extracted = Path.Combine(root, "extracted");
            await downloader.ExtractAsync(archive, extracted, TestContext.Current.CancellationToken);
            Assert.True(File.Exists(Path.Combine(extracted, "bin", "Runner.Listener.exe")));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    private sealed class Handler(string payload) : HttpMessageHandler
    {
        internal (HttpStatusCode Status, string Body, string? Remaining)? Release { get; set; }
        internal bool Redirect { get; set; }
        internal List<(string Url, string? Authorization)> Requests { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add((request.RequestUri!.AbsoluteUri, request.Headers.Authorization?.ToString()));
            if (Redirect && request.RequestUri.Host == "example.test")
            {
                var redirect = new HttpResponseMessage(HttpStatusCode.Redirect) { Content = new StringContent("") };
                redirect.Headers.Location = new("https://other.test/runner.zip");
                return Task.FromResult(redirect);
            }
            if (request.RequestUri.Host == "other.test") return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(payload) });
            var result = Release ?? (HttpStatusCode.OK, payload, null);
            var response = new HttpResponseMessage(result.Item1) { Content = new StringContent(result.Item2) };
            if (result.Item3 is not null) response.Headers.TryAddWithoutValidation("X-RateLimit-Remaining", result.Item3);
            return Task.FromResult(response);
        }
    }

    private sealed class Processes : IProcessRunner
    {
        internal bool Authenticated { get; init; }
        internal bool Missing { get; init; }
        internal string? Release { get; init; }
        internal string? Failure { get; init; }
        internal int Calls { get; private set; }
        internal ProcessSpec? Last { get; private set; }
        public Task<ProcessResult> RunAsync(ProcessSpec spec, TimeSpan timeout, CancellationToken cancellationToken = default)
        {
            Calls++;
            Last = spec;
            if (Missing) throw new System.ComponentModel.Win32Exception(2);
            if (spec.Arguments[0] == "auth") return Task.FromResult(new ProcessResult(Authenticated ? 0 : 1, "", ""));
            return Task.FromResult(new ProcessResult(Release is null ? 1 : 0, Release ?? "", Failure ?? ""));
        }
        public IManagedProcess Start(ProcessSpec spec) => throw new NotSupportedException();
        public int StartDetached(ProcessSpec spec) => throw new NotSupportedException();
    }

    private sealed class RedirectHandler : DelegatingHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            HttpResponseMessage response = await base.SendAsync(request, cancellationToken);
            if (response.StatusCode != HttpStatusCode.Redirect) return response;
            Uri redirect = response.Headers.Location!;
            response.Dispose();
            using var next = new HttpRequestMessage(request.Method, redirect);
            return await base.SendAsync(next, cancellationToken);
        }
    }
}
