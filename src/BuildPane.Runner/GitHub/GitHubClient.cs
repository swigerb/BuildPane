using System.Net.Http.Headers;
using System.Text.Json;
using BuildPane.Core.Abstractions;
using BuildPane.Core.Models;

namespace BuildPane.Runner.GitHub;

public sealed class GitHubClient(IProcessRunner processes, HttpClient http, ISecretRedactor redactor) : IGitHubClient
{
    private static readonly ProductInfoHeaderValue UserAgent = new("BuildPane", typeof(GitHubClient).Assembly.GetName().Version?.ToString() ?? "1.0");

    public async Task<GitHubCliStatus> GetCliStatusAsync(string gitHubUrl, CancellationToken cancellationToken = default)
    {
        try
        {
            ProcessResult result = await processes.RunAsync(new("gh", ["auth", "status", "--hostname", new Uri(gitHubUrl).Host]), TimeSpan.FromSeconds(15), cancellationToken);
            return result.ExitCode == 0 ? GitHubCliStatus.Authenticated : GitHubCliStatus.NotAuthenticated;
        }
        catch (System.ComponentModel.Win32Exception) { return GitHubCliStatus.NotInstalled; }
    }

    public async Task<string?> GetLatestRunnerReleaseAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            if (await GetCliStatusAsync("https://github.com", cancellationToken) != GitHubCliStatus.Authenticated) return null;
            ProcessResult result = await processes.RunAsync(new("gh", ["api", "--hostname", "github.com", "repos/actions/runner/releases/latest"]), TimeSpan.FromSeconds(30), cancellationToken);
            return result.ExitCode == 0 && !string.IsNullOrWhiteSpace(result.StandardOutput) ? result.StandardOutput : null;
        }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or TimeoutException or IOException) { return null; }
    }

    public async Task<IReadOnlyList<string>?> GetRunnerLabelsAsync(RunnerScope scope, string target, string gitHubUrl, long runnerId, CancellationToken cancellationToken = default)
    {
        try
        {
            if (await GetCliStatusAsync(gitHubUrl, cancellationToken) != GitHubCliStatus.Authenticated) return null;
            string path = $"{(scope == RunnerScope.Repository ? "repos" : "orgs")}/{target}/actions/runners/{runnerId.ToString(System.Globalization.CultureInfo.InvariantCulture)}";
            ProcessResult result = await processes.RunAsync(new("gh", ["api", "--hostname", new Uri(gitHubUrl).Host, path]), TimeSpan.FromSeconds(30), cancellationToken);
            if (result.ExitCode != 0) return null;
            using JsonDocument document = JsonDocument.Parse(result.StandardOutput);
            return [.. document.RootElement.GetProperty("labels").EnumerateArray()
                .Where(label => label.GetProperty("type").GetString() == "custom").Select(label => label.GetProperty("name").GetString()!)];
        }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or TimeoutException or IOException or JsonException or KeyNotFoundException or InvalidOperationException) { return null; }
    }

    public async Task<RunnerVersionSupport?> GetRunnerVersionSupportAsync(RunnerScope scope, string target, string gitHubUrl, string version, CancellationToken cancellationToken = default)
    {
        try
        {
            string path = $"{(scope == RunnerScope.Repository ? "repos" : "orgs")}/{target}/actions/runners/deprecations/{version}";
            ProcessResult result = await processes.RunAsync(new("gh", ["api", "--hostname", new Uri(gitHubUrl).Host, path]), TimeSpan.FromSeconds(10), cancellationToken);
            if (result.ExitCode != 0) return null;
            using JsonDocument document = JsonDocument.Parse(result.StandardOutput);
            // Null means that no end is scheduled. A missing value would be an answer of another kind.
            JsonElement end = document.RootElement.GetProperty("runtime_deprecates_at");
            return new(end.ValueKind == JsonValueKind.Null ? null : end.GetDateTimeOffset());
        }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or TimeoutException or IOException or JsonException or KeyNotFoundException or InvalidOperationException or FormatException) { return null; }
    }

    public async Task<SecretValue> CreateRunnerTokenAsync(RunnerTokenKind kind, RunnerScope scope, string target, string gitHubUrl, CancellationToken cancellationToken = default)
    {
        if (await GetCliStatusAsync(gitHubUrl, cancellationToken) != GitHubCliStatus.Authenticated)
            throw new RegistrationTokenRequiredException("GitHub CLI is not authenticated; run gh auth login, or enter a runner token manually (--token-stdin).");
        string path = scope == RunnerScope.Repository ? $"repos/{target}/actions/runners/{(kind == RunnerTokenKind.Registration ? "registration" : "remove")}-token" : $"orgs/{target}/actions/runners/{(kind == RunnerTokenKind.Registration ? "registration" : "remove")}-token";
        ProcessResult result = await processes.RunAsync(new("gh", ["api", "--hostname", new Uri(gitHubUrl).Host, "-X", "POST", path]), TimeSpan.FromSeconds(30), cancellationToken);
        if (result.ExitCode != 0) throw new RegistrationTokenRequiredException("GitHub CLI could not obtain a runner token: " + redactor.Redact(result.StandardError.Trim()));
        try
        {
            using JsonDocument document = JsonDocument.Parse(result.StandardOutput);
            string token = document.RootElement.GetProperty("token").GetString() ?? "";
            if (string.IsNullOrWhiteSpace(token)) throw new RegistrationTokenRequiredException("GitHub CLI returned no runner token.");
            redactor.AddSecret(token);
            return new(token);
        }
        catch (Exception exception) when (exception is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            throw new RegistrationTokenRequiredException("GitHub CLI returned an invalid token response.");
        }
    }

    public async Task<RepositoryVisibility> GetVisibilityAsync(string repository, string gitHubUrl, CancellationToken cancellationToken = default)
    {
        Task<RepositoryVisibility> authenticated = AuthenticatedVisibilityAsync(repository, gitHubUrl, cancellationToken);
        Task delay = Task.Delay(TimeSpan.FromSeconds(1), cancellationToken);
        Task first = await Task.WhenAny(authenticated, delay);
        if (first == authenticated && await authenticated != RepositoryVisibility.Unknown) return await authenticated;
        Task<RepositoryVisibility> anonymous = AnonymousVisibilityAsync(repository, gitHubUrl, cancellationToken);
        Task<RepositoryVisibility> completed = await Task.WhenAny(authenticated, anonymous);
        try
        {
            RepositoryVisibility result = await completed;
            if (result != RepositoryVisibility.Unknown) return result;
        }
        catch (Exception error) when (error is HttpRequestException or JsonException or IOException) { }
        try { return await (completed == authenticated ? anonymous : authenticated); }
        catch (Exception error) when (error is HttpRequestException or JsonException or IOException) { return RepositoryVisibility.Unknown; }
    }

    private async Task<RepositoryVisibility> AuthenticatedVisibilityAsync(string repository, string gitHubUrl, CancellationToken cancellationToken)
    {
        try
        {
            if (await GetCliStatusAsync(gitHubUrl, cancellationToken) == GitHubCliStatus.Authenticated)
            {
                ProcessResult result = await processes.RunAsync(new("gh", ["api", "--hostname", new Uri(gitHubUrl).Host, $"repos/{repository}", "--jq", ".visibility // (if .private then \"private\" else \"public\" end)"]), TimeSpan.FromSeconds(20), cancellationToken);
                if (result.ExitCode == 0 && Visibility(result.StandardOutput.Trim()) is RepositoryVisibility found) return found;
            }
        }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or IOException) { }
        return RepositoryVisibility.Unknown;
    }

    private async Task<RepositoryVisibility> AnonymousVisibilityAsync(string repository, string gitHubUrl, CancellationToken cancellationToken)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, Api(gitHubUrl, "repos/" + repository));
            request.Headers.UserAgent.Add(UserAgent);
            using HttpResponseMessage response = await http.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode) return RepositoryVisibility.Unknown;
            using JsonDocument document = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken);
            if (document.RootElement.TryGetProperty("private", out JsonElement value) && value.ValueKind == JsonValueKind.False) return RepositoryVisibility.Public;
        }
        catch (HttpRequestException) { return RepositoryVisibility.Unknown; }
        return RepositoryVisibility.Unknown;
    }

    private static Uri Api(string url, string path)
    {
        var uri = new Uri(url);
        return uri.Host == "github.com" ? new Uri("https://api.github.com/" + path) : new Uri(uri, "api/v3/" + path);
    }

    private static RepositoryVisibility? Visibility(string value) => value.ToUpperInvariant() switch { "PUBLIC" => RepositoryVisibility.Public, "PRIVATE" => RepositoryVisibility.Private, "INTERNAL" => RepositoryVisibility.Internal, _ => null };
}
