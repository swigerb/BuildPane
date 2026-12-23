using System.Net;
using System.Security.Cryptography;
using BuildPane.Core.Configuration;
using BuildPane.Core.Models;
using BuildPane.Runner.Distribution;

namespace BuildPane.Tests.Runner;

public sealed class RunnerDownloaderTests
{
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
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(payload) });
    }
}
