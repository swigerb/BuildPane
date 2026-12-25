using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using BuildPane.Core.Abstractions;
using BuildPane.Core.Models;

namespace BuildPane.Runner.Distribution;

public sealed class RunnerDownloader(HttpClient http, IAppPaths paths, string? runtimeId = null, IGitHubClient? github = null) : IRunnerDownloader
{
    private readonly string rid = runtimeId ?? (OperatingSystem.IsWindows() ? "win" : OperatingSystem.IsMacOS() ? "osx" : "linux") + "-" + (RuntimeInformation.OSArchitecture == Architecture.Arm64 ? "arm64" : "x64");
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> hashes = new(StringComparer.Ordinal);
    private const string RateLimitMessage = "GitHub's API rate limit was reached while looking up the latest runner release. Wait and try again, or sign in with 'gh auth login' and retry.";

    public async Task<RunnerRelease> GetLatestReleaseAsync(CancellationToken cancellationToken = default)
    {
        using HttpRequestMessage request = new(HttpMethod.Get, "https://api.github.com/repos/actions/runner/releases/latest");
        request.Headers.UserAgent.ParseAdd("BuildPane");
        using HttpResponseMessage response = await http.SendAsync(request, cancellationToken);
        if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests &&
            IsRateLimited(response, await response.Content.ReadAsStringAsync(cancellationToken)))
        {
            string? fallback = github is null ? null : await github.GetLatestRunnerReleaseAsync(cancellationToken);
            if (fallback is null) throw new BuildPaneException(RateLimitMessage);
            return Release(fallback);
        }
        response.EnsureSuccessStatusCode();
        return Release(await response.Content.ReadAsStringAsync(cancellationToken));
    }

    private static bool IsRateLimited(HttpResponseMessage response, string body)
    {
        if (response.StatusCode is not (HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests)) return false;
        return response.StatusCode == HttpStatusCode.TooManyRequests ||
            response.Headers.TryGetValues("X-RateLimit-Remaining", out var remaining) && remaining.Any(value => value.Trim() == "0") ||
            body.Contains("rate limit", StringComparison.OrdinalIgnoreCase) || body.Contains("rate_limit", StringComparison.OrdinalIgnoreCase) ||
            body.Contains("ratelimit", StringComparison.OrdinalIgnoreCase);
    }

    private RunnerRelease Release(string json)
    {
        using JsonDocument document = JsonDocument.Parse(json);
        JsonElement root = document.RootElement;
        string version = root.GetProperty("tag_name").GetString()!.TrimStart('v');
        string notes = root.TryGetProperty("body", out JsonElement body) ? body.GetString() ?? "" : "";
        string? fromNotes = Regex.Match(notes, $@"(?im)BEGIN SHA {Regex.Escape(rid)}\s*\r?\n\s*([a-fA-F0-9]{{64}})").Groups[1].Value;
        if (string.IsNullOrEmpty(fromNotes)) fromNotes = null;
        foreach (JsonElement asset in root.GetProperty("assets").EnumerateArray())
        {
            string name = asset.GetProperty("name").GetString() ?? "";
            if (!name.StartsWith($"actions-runner-{rid}-{version}.", StringComparison.Ordinal) || !(name.EndsWith(".zip", StringComparison.Ordinal) || name.EndsWith(".tar.gz", StringComparison.Ordinal))) continue;
            string? digest = asset.TryGetProperty("digest", out JsonElement value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
            if (digest?.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase) == true) digest = digest[7..];
            if (digest is not null && !Regex.IsMatch(digest, "^[a-fA-F0-9]{64}$")) throw new BuildPaneException("The runner release contains an invalid SHA-256 digest.");
            if (digest is not null && fromNotes is not null && !digest.Equals(fromNotes, StringComparison.OrdinalIgnoreCase)) throw new BuildPaneException("The runner release SHA-256 digests disagree.");
            string? hash = digest ?? fromNotes;
            if (hash is null) throw new BuildPaneException("The runner release contains no SHA-256 digest.");
            return new(version, rid, name, new(asset.GetProperty("browser_download_url").GetString()!), asset.GetProperty("size").GetInt64(), hash.ToLowerInvariant());
        }
        throw new BuildPaneException($"No runner asset is available for {rid}.");
    }

    public async Task<string> DownloadAsync(RunnerRelease release, IProgress<DownloadProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        paths.EnsureCreated();
        string final = Path.Combine(paths.DownloadsDirectory, Path.GetFileName(release.AssetName));
        if (File.Exists(final))
        {
            if (await HashAsync(final, cancellationToken) == release.Sha256) { hashes[final] = release.Sha256; return final; }
            File.Delete(final);
        }
        string temp = final + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using HttpResponseMessage response = await http.GetAsync(release.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            response.EnsureSuccessStatusCode();
            await using (FileStream file = new(temp, FileMode.CreateNew))
            {
                await using Stream source = await response.Content.ReadAsStreamAsync(cancellationToken);
                byte[] buffer = new byte[81920];
                long total = 0;
                int count;
                while ((count = await source.ReadAsync(buffer, cancellationToken)) != 0)
                {
                    await file.WriteAsync(buffer.AsMemory(0, count), cancellationToken);
                    total += count;
                    progress?.Report(new(total, response.Content.Headers.ContentLength));
                }
            }
            if (await HashAsync(temp, cancellationToken) != release.Sha256) throw new BuildPaneException("Runner SHA-256 verification failed.");
            File.Move(temp, final);
            hashes[final] = release.Sha256;
            return final;
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    public async Task ExtractAsync(string archivePath, string destinationDirectory, CancellationToken cancellationToken = default)
    {
        if (!File.Exists(archivePath)) throw new BuildPaneException("The runner archive is missing.");
        if (hashes.TryGetValue(archivePath, out string? hash) && await HashAsync(archivePath, cancellationToken) != hash) throw new BuildPaneException("Runner SHA-256 verification failed.");
        await Task.Run(() => SafeExtractor.Extract(archivePath, destinationDirectory), cancellationToken);
    }

    internal static async Task<string> HashAsync(string path, CancellationToken cancellationToken = default)
    {
        await using FileStream stream = File.OpenRead(path);
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, cancellationToken));
    }
}
