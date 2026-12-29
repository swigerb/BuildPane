using BuildPane.Core.Abstractions;
using BuildPane.Runner.Processes;

namespace BuildPane.Cli.Doctor.Checks;

public sealed class GitHubChecks(IGitHubClient github, HttpClient http, string gitHubUrl = "https://github.com") : IDoctorCheck
{
    public string Name => "GitHub CLI and connectivity";

    public async Task<DoctorResult> CheckAsync(CancellationToken cancellationToken = default)
    {
        GitHubCliStatus status = await github.GetCliStatusAsync(gitHubUrl, cancellationToken);
        string auth = status switch
        {
            GitHubCliStatus.Authenticated => "gh authenticated",
            GitHubCliStatus.NotAuthenticated => "gh is not authenticated",
            _ => "gh is not installed",
        };
        if (status != GitHubCliStatus.NotInstalled && ProgramPath.Find("gh") is { } path) auth += $" ({path})";
        Uri baseUri = new(gitHubUrl.TrimEnd('/') + "/");
        Uri endpoint = baseUri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase)
            ? new Uri("https://api.github.com/") : new Uri(baseUri, "api/v3/");
        using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
        request.Headers.UserAgent.ParseAdd("BuildPane");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        using HttpResponseMessage response = await http.SendAsync(request, timeout.Token);
        if (!response.IsSuccessStatusCode)
        {
            return new(Name, DoctorSeverity.Failed, $"{auth}; GitHub returned {(int)response.StatusCode}.");
        }
        return new(Name, status == GitHubCliStatus.Authenticated ? DoctorSeverity.Passed : DoctorSeverity.Warning,
            $"{auth}; GitHub reachable.");
    }
}
