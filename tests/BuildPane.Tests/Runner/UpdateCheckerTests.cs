using System.Net;
using BuildPane.Cli.Composition;
using BuildPane.Core.Abstractions;
using BuildPane.Core.Models;
using BuildPane.Runner.Distribution;
using BuildPane.Tests.Platform;
using Microsoft.Extensions.Time.Testing;

namespace BuildPane.Tests.Runner;

public sealed class UpdateCheckerTests : IDisposable
{
    private const string Releases = """
        [{"tag_name":"v9.0.0","draft":true,"prerelease":false},{"tag_name":"nightly","draft":false,"prerelease":false},
         {"tag_name":"v0.4.0-rc.2","draft":false,"prerelease":true},{"tag_name":"v0.2.9","draft":false,"prerelease":false},
         {"tag_name":"v0.3.0","draft":false,"prerelease":false},{"tag_name":"v0.3.5","draft":false,"prerelease":true}]
        """;

    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private readonly TestPaths paths = new();
    private readonly FakeTimeProvider time = new(new(2026, 12, 30, 0, 0, 0, TimeSpan.Zero));
    private readonly GitHub gitHub = new();
    private readonly Config config = new();
    private readonly HttpClient http;

    public UpdateCheckerTests() => http = new(gitHub);

    public void Dispose()
    {
        http.Dispose();
        gitHub.Dispose();
        if (Directory.Exists(paths.Root)) Directory.Delete(paths.Root, true);
    }

    private UpdateChecker Checker() => new(http, paths, config, time);

    [Theory]
    [InlineData("0.2.0", "0.3.0")]
    [InlineData("0.3.0", null)]
    [InlineData("0.10.0", null)]
    [InlineData("0.3.0-rc.1", "0.4.0-rc.2")]
    [InlineData("0.4.0-rc.2", null)]
    [InlineData("0.4.0-rc.10", null)]
    [InlineData("unknown", null)]
    public async Task Only_a_newer_release_is_found_and_a_prerelease_only_for_who_uses_one(string current, string? expected)
    {
        Assert.Equal(expected, (await Checker().FindAsync(current, Token))?.Text);
        Assert.Equal(expected, (await Checker().CheckAsync(current, Token))?.Text);
    }

    [Fact]
    public async Task GitHub_is_asked_once_a_day_also_when_it_does_not_answer()
    {
        Assert.NotNull(await Checker().FindAsync("0.2.0", Token));
        Assert.NotNull(await Checker().FindAsync("0.2.0", Token));
        Assert.Equal(1, gitHub.Requests);
        gitHub.Status = HttpStatusCode.ServiceUnavailable;
        time.Advance(TimeSpan.FromDays(1));
        // What is known stays known.
        Assert.NotNull(await Checker().FindAsync("0.2.0", Token));
        Assert.NotNull(await Checker().FindAsync("0.2.0", Token));
        Assert.Equal(2, gitHub.Requests);
        // After an upgrade the last answer is compared again.
        Assert.Null(await Checker().FindAsync("0.3.0", Token));
        gitHub.Status = HttpStatusCode.OK;
        time.Advance(TimeSpan.FromDays(1));
        Assert.NotNull(await Checker().FindAsync("0.2.0", Token));
        Assert.Equal(3, gitHub.Requests);
    }

    [Fact]
    public async Task Nothing_is_sent_when_turned_off_unless_asked_for()
    {
        config.Settings = new() { CheckForUpdates = false };
        Assert.Null(await Checker().FindAsync("0.2.0", Token));
        Assert.Equal(0, gitHub.Requests);
        Assert.NotNull(await Checker().CheckAsync("0.2.0", Token));
        Assert.Equal("BuildPane", gitHub.UserAgent);
    }

    [Theory]
    [InlineData(null, "")]
    [InlineData(HttpStatusCode.Forbidden, "limit for requests")]
    [InlineData(HttpStatusCode.OK, "unexpected answer")]
    public async Task Failures_are_silent_in_the_background_and_told_when_asked_for(HttpStatusCode? status, string reason)
    {
        gitHub.Status = status;
        gitHub.Body = "{}";
        Assert.Null(await Checker().FindAsync("0.2.0", Token));
        BuildPaneException error = await Assert.ThrowsAsync<BuildPaneException>(() => Checker().CheckAsync("0.2.0", Token));
        Assert.StartsWith("Could not check for a newer version: ", error.Message);
        Assert.Contains(reason, error.Message);
        Assert.Equal(ErrorCodes.GitHub, error.Code);
    }

    [Fact]
    public async Task A_broken_file_is_replaced()
    {
        Directory.CreateDirectory(paths.StateDirectory);
        await File.WriteAllTextAsync(Path.Combine(paths.StateDirectory, "buildpane-release.json"), "{", Token);
        Assert.NotNull(await Checker().FindAsync("0.2.0", Token));
    }

    [Fact]
    public void Versions_are_ordered_as_SemVer_says()
    {
        string[] order = ["1.0.0-alpha", "1.0.0-alpha.1", "1.0.0-alpha.beta", "1.0.0-beta", "1.0.0-beta.2", "1.0.0-beta.11", "1.0.0-rc.1", "1.0.0", "1.0.1", "1.2.0", "1.10.0", "2.0.0"];
        ReleaseVersion[] versions = [.. order.Select(Version)];
        Assert.Equal(order, versions.Reverse().Order().Select(version => version.Text));
        Assert.Equal(Version("1.0.0"), Version("v1.0.0+abc"));
        foreach (string text in new[] { "", "1.0", "1.0.0-", "1.0.0 ", "x1.0.0", "1.0.0.0", "1.0.0\n" }) Assert.False(ReleaseVersion.TryParse(text, out _), text);
    }

    [Theory]
    [InlineData("/home/me/.dotnet/tools/buildpane", "/home/me/.dotnet/tools/.store/buildpane/0.2.0/buildpane/0.2.0/tools/net11.0/any/", "dotnet tool update -g BuildPane")]
    [InlineData(@"C:\Users\me\.dotnet\tools\buildpane.exe", @"C:\Users\me\.dotnet\tools\.store\buildpane\0.2.0\buildpane\0.2.0\tools\net11.0\any\", "dotnet tool update -g BuildPane")]
    [InlineData("/opt/tools/buildpane", "/opt/tools/.store/buildpane/0.2.0/x/", "dotnet tool update --tool-path <folder> BuildPane")]
    [InlineData("/opt/homebrew/Cellar/buildpane/0.2.0/bin/buildpane", "/opt/homebrew/Cellar/buildpane/0.2.0/bin/", "brew upgrade buildpane")]
    [InlineData(@"C:\Users\me\AppData\Local\Microsoft\WinGet\Packages\Swigerb.BuildPane_Microsoft.Winget.Source_8wekyb3d8bbwe\buildpane.exe", @"C:\x\", "winget upgrade Swigerb.BuildPane")]
    [InlineData("/home/me/bin/buildpane", "/home/me/bin/", "https://github.com/swigerb/BuildPane/releases/tag/v0.3.0")]
    public void Advice_fits_the_installation(string executable, string directory, string advice) =>
        Assert.Equal(advice, UpgradeAdvice.For(Version("0.3.0"), executable, directory));

    [Fact]
    public void Tool_needs_the_version_for_a_prerelease() =>
        Assert.Equal("dotnet tool update -g BuildPane --version 0.4.0-rc.2", UpgradeAdvice.For(Version("0.4.0-rc.2"), null, "/root/.dotnet/tools/.store/buildpane/1/"));

    private static ReleaseVersion Version(string text) => ReleaseVersion.TryParse(text, out ReleaseVersion? version) ? version : throw new FormatException(text);

    private sealed class GitHub : HttpMessageHandler
    {
        /// <summary>Null for no connection.</summary>
        internal HttpStatusCode? Status { get; set; } = HttpStatusCode.OK;
        internal string Body { get; set; } = Releases;
        internal int Requests { get; private set; }
        internal string? UserAgent { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            UserAgent = request.Headers.UserAgent.ToString();
            return Status is { } status ? Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(Body) }) : throw new HttpRequestException("No connection.");
        }
    }

    private sealed class Config : IConfigStore
    {
        internal BuildPaneSettings Settings { get; set; } = new();
        public Task<BuildPaneConfig> LoadAsync(CancellationToken cancellationToken = default) => Task.FromResult(new BuildPaneConfig { Settings = Settings });
        public Task<BuildPaneConfig> UpdateAsync(Func<BuildPaneConfig, BuildPaneConfig> update, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
