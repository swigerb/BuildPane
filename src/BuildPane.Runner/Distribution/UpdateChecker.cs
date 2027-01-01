using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using BuildPane.Core.Abstractions;
using BuildPane.Core.Models;

namespace BuildPane.Runner.Distribution;

/// <summary>Sends nothing but the request itself: no version, no name and no account.</summary>
public sealed class UpdateChecker(HttpClient http, IAppPaths paths, IConfigStore config, TimeProvider time) : IUpdateChecker
{
    private static readonly TimeSpan Interval = TimeSpan.FromDays(1);
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);
    private readonly string file = Path.Combine(paths.StateDirectory, "buildpane-release.json");

    public async Task<ReleaseVersion?> FindAsync(string current, CancellationToken cancellationToken = default)
    {
        try
        {
            if (!(await config.LoadAsync(cancellationToken)).Settings.CheckForUpdates) return null;
            Entry? known = await ReadAsync(cancellationToken);
            DateTimeOffset now = time.GetUtcNow();
            if (known is null || known.CheckedAt > now || now - known.CheckedAt >= Interval)
            {
                // Written first, so that a failure is not repeated by every dashboard that opens.
                known = new(now, known?.Stable, known?.Newest);
                if (!await WriteAsync(known, cancellationToken)) return Newer(current, known);
                try
                {
                    known = await AskAsync(cancellationToken);
                    await WriteAsync(known, cancellationToken);
                }
                catch (Exception error) when (error is not OutOfMemoryException && !(error is OperationCanceledException && cancellationToken.IsCancellationRequested)) { }
            }
            return Newer(current, known);
        }
        catch (Exception error) when (error is not OutOfMemoryException && !(error is OperationCanceledException && cancellationToken.IsCancellationRequested)) { return null; }
    }

    public async Task<ReleaseVersion?> CheckAsync(string current, CancellationToken cancellationToken = default)
    {
        Entry entry;
        try { entry = await AskAsync(cancellationToken); }
        catch (Exception error) when (error is HttpRequestException or JsonException or IOException or KeyNotFoundException or InvalidOperationException || error is OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            string reason = error is HttpRequestException { StatusCode: HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests } ? "GitHub's limit for requests from this address is used up; try again in an hour."
                : error is OperationCanceledException ? "GitHub did not answer in time." : error is HttpRequestException ? error.Message : "GitHub returned an unexpected answer.";
            throw new BuildPaneException("Could not check for a newer version: " + reason) { Code = ErrorCodes.GitHub };
        }
        await WriteAsync(entry, cancellationToken);
        return Newer(current, entry);
    }

    private static ReleaseVersion? Newer(string current, Entry entry)
    {
        if (!ReleaseVersion.TryParse(current, out ReleaseVersion? own)) return null;
        return ReleaseVersion.TryParse(own.IsPrerelease ? entry.Newest : entry.Stable, out ReleaseVersion? latest) && latest > own ? latest : null;
    }

    private async Task<Entry> AskAsync(CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(Timeout);
        // The latest release alone would leave out prereleases.
        using HttpRequestMessage request = new(HttpMethod.Get, "https://api.github.com/repos/swigerb/BuildPane/releases?per_page=30");
        request.Headers.UserAgent.ParseAdd("BuildPane");
        using HttpResponseMessage response = await http.SendAsync(request, deadline.Token);
        response.EnsureSuccessStatusCode();
        using JsonDocument document = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(deadline.Token), cancellationToken: deadline.Token);
        List<(ReleaseVersion Version, bool Stable)> releases = [];
        foreach (JsonElement release in document.RootElement.EnumerateArray())
            if (!release.GetProperty("draft").GetBoolean() && ReleaseVersion.TryParse(release.GetProperty("tag_name").GetString(), out ReleaseVersion? version))
                releases.Add((version, !version.IsPrerelease && !release.GetProperty("prerelease").GetBoolean()));
        return new(time.GetUtcNow(), releases.Where(release => release.Stable).Select(release => release.Version).Max()?.Text, releases.Select(release => release.Version).Max()?.Text);
    }

    private async Task<Entry?> ReadAsync(CancellationToken cancellationToken)
    {
        try
        {
            await using FileStream stream = new(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return await JsonSerializer.DeserializeAsync(stream, UpdateCheckerJsonContext.Default.Entry, cancellationToken);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    private async Task<bool> WriteAsync(Entry entry, CancellationToken cancellationToken)
    {
        string temporary = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(paths.StateDirectory);
            await using (FileStream stream = new(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                await JsonSerializer.SerializeAsync(stream, entry, UpdateCheckerJsonContext.Default.Entry, cancellationToken);
            File.Move(temporary, file, true);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
        finally
        {
            try { File.Delete(temporary); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <param name="Newest">The newest of all, which can be a prerelease.</param>
    internal sealed record Entry(DateTimeOffset CheckedAt, string? Stable, string? Newest);
}

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(UpdateChecker.Entry))]
internal sealed partial class UpdateCheckerJsonContext : JsonSerializerContext;
