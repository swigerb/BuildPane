using System.ComponentModel;
using System.Globalization;
using System.Text.Json;
using BuildPane.Core.Abstractions;
using BuildPane.Core.Models;

namespace BuildPane.Runner.Builds;

/// <summary>
/// Reads the workflow files on the default branch of many repositories with few requests, which only GraphQL can do.
/// Code search would leave out forks and allows only a few searches a minute.
/// </summary>
public sealed class RepositoryDiscovery(IProcessRunner processes, ISecretRedactor redactor) : IRepositoryDiscovery
{
    internal const int PageSize = 25;
    /// <summary>For a page that GitHub could not put together in time.</summary>
    internal const int SmallPageSize = 5;
    // The account's own repositories come first: members of large organizations can reach thousands of others, and few of
    // those allow them to add a runner.
    private static readonly string[][] Relations = [["OWNER"], ["COLLABORATOR", "ORGANIZATION_MEMBER"]];
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);

    // Passed on a command line, so without quotes and line breaks.
    private const string Query = "query($first: Int!, $after: String, $path: String!, $relations: [RepositoryAffiliation]!) { viewer { repositories(first: $first, after: $after, isArchived: false, " +
        "affiliations: $relations, ownerAffiliations: $relations, orderBy: {field: PUSHED_AT, direction: DESC}) " +
        "{ pageInfo { hasNextPage endCursor } nodes { nameWithOwner visibility viewerCanAdminister isDisabled " +
        "object(expression: $path) { ... on Tree { entries { name object { ... on Blob { text } } } } } } } } }";

    public async Task<DiscoveryResult> FindAsync(string gitHubUrl, int limit, CancellationToken cancellationToken = default)
    {
        string host = new Uri(gitHubUrl).Host.ToLowerInvariant();
        List<DiscoveredRepository> found = [];
        int seen = 0, size = PageSize, group = 0;
        string? cursor = null, problem = null;
        while (true)
        {
            try
            {
                Page page = await ReadAsync(host, Relations[group], Math.Min(size, limit - seen), cursor, cancellationToken);
                found.AddRange(page.Found);
                seen += page.Count;
                cursor = page.Next;
                problem ??= page.Problem;
            }
            catch (UnavailableException) when (size > SmallPageSize) { size = SmallPageSize; continue; }
            // The first page has nothing to keep.
            catch (BuildPaneException error) when (seen > 0) { return Result(true, error.Message); }
            bool last = cursor is null && group == Relations.Length - 1;
            if (last || seen >= limit) return Result(!last, problem);
            if (cursor is null) group++;
        }

        DiscoveryResult Result(bool more, string? reason) => new([.. found.DistinctBy(item => item.Repository)], seen, more, reason);
    }

    private async Task<Page> ReadAsync(string host, string[] relations, int count, string? cursor, CancellationToken cancellationToken)
    {
        ProcessResult result;
        string[] after = cursor is null ? [] : ["-f", "after=" + cursor];
        try
        {
            result = await processes.RunAsync(new("gh", ["api", "graphql", "--hostname", host, "-f", "query=" + Query, "-F", "first=" + count.ToString(CultureInfo.InvariantCulture),
                "-f", "path=HEAD:.github/workflows", .. relations.SelectMany(relation => new[] { "-f", "relations[]=" + relation }), .. after]), Timeout, cancellationToken);
        }
        catch (Win32Exception) { throw new BuildPaneException("GitHub CLI (gh) is not installed; get it from https://cli.github.com.") { Code = ErrorCodes.GitHub }; }
        catch (TimeoutException) { throw new UnavailableException("GitHub did not answer in time."); }

        string detail = redactor.Redact(result.StandardError.Trim().Split('\n')[0].Trim());
        // gh exits with 4 when it has no credentials for the host.
        if (result.ExitCode == 4 || detail.Contains("HTTP 401", StringComparison.Ordinal))
            throw new BuildPaneException($"GitHub CLI (gh) is not signed in to {host}; run gh auth login --hostname {host}.") { Code = ErrorCodes.GitHub };
        try
        {
            using JsonDocument document = JsonDocument.Parse(result.StandardOutput);
            JsonElement root = document.RootElement;
            string? error = root.TryGetProperty("errors", out JsonElement errors) && errors.ValueKind == JsonValueKind.Array && errors.GetArrayLength() > 0
                ? redactor.Redact(errors[0].TryGetProperty("message", out JsonElement message) ? message.GetString() ?? "" : "") : null;
            // GitHub sends what it could read next to the errors, for example when an organization requires single sign-on.
            if (root.TryGetProperty("data", out JsonElement data) && data.ValueKind == JsonValueKind.Object &&
                data.TryGetProperty("viewer", out JsonElement viewer) && viewer.ValueKind == JsonValueKind.Object) return Read(host, viewer.GetProperty("repositories"), error);
            detail = error ?? detail;
        }
        catch (JsonException) { }
        catch (Exception error) when (error is KeyNotFoundException or InvalidOperationException) { throw new BuildPaneException("GitHub returned an unexpected answer.") { Code = ErrorCodes.GitHub }; }
        if (detail.Contains("rate limit", StringComparison.OrdinalIgnoreCase)) throw new BuildPaneException("GitHub's request limit is used up. Try again later.") { Code = ErrorCodes.GitHub };
        throw new UnavailableException("GitHub could not list the repositories" + (detail.Length == 0 ? "." : ": " + detail));
    }

    private static Page Read(string host, JsonElement repositories, string? error)
    {
        List<DiscoveredRepository> found = [];
        int count = 0;
        foreach (JsonElement node in repositories.GetProperty("nodes").EnumerateArray())
        {
            count++;
            if (node.ValueKind != JsonValueKind.Object || node.GetProperty("isDisabled").GetBoolean() ||
                !GitHubRepository.TryCreate(host, node.GetProperty("nameWithOwner").GetString() ?? "", out GitHubRepository? repository)) continue;
            // Null without workflows, and an empty object when the path is not a folder.
            if (node.GetProperty("object") is not { ValueKind: JsonValueKind.Object } folder || !folder.TryGetProperty("entries", out JsonElement entries) || entries.ValueKind != JsonValueKind.Array) continue;
            (SelfHostedUse Use, IReadOnlyList<string> Labels)[] workflows = [.. entries.EnumerateArray()
                .Where(entry => Path.GetExtension(entry.GetProperty("name").GetString()) is ".yml" or ".yaml")
                .Select(Text).OfType<string>().Select(WorkflowRunners.Read)];
            SelfHostedUse use = workflows.Select(item => item.Use).DefaultIfEmpty().Max();
            if (use == SelfHostedUse.No) continue;
            RepositoryVisibility visibility = Enum.TryParse(node.GetProperty("visibility").GetString(), true, out RepositoryVisibility value) ? value : RepositoryVisibility.Unknown;
            found.Add(new(repository, visibility, node.GetProperty("viewerCanAdminister").GetBoolean(), use,
                [.. workflows.SelectMany(item => item.Labels).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase)]));
        }
        JsonElement info = repositories.GetProperty("pageInfo");
        string? next = count > 0 && info.GetProperty("hasNextPage").GetBoolean() ? info.GetProperty("endCursor").GetString() : null;
        return new(found, count, next, error is null ? null : "Some repositories could not be read: " + error);
    }

    private static string? Text(JsonElement entry) =>
        entry.GetProperty("object") is { ValueKind: JsonValueKind.Object } file && file.TryGetProperty("text", out JsonElement text) ? text.GetString() : null;

    private sealed record Page(IReadOnlyList<DiscoveredRepository> Found, int Count, string? Next, string? Problem);

    private sealed class UnavailableException(string message) : BuildPaneException(message);
}
