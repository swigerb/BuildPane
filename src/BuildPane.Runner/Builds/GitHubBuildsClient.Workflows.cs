using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using BuildPane.Core.Models;

namespace BuildPane.Runner.Builds;

public sealed partial class GitHubBuildsClient
{
    private const int ConcurrentFiles = 4;
    private const int MaxWorkflowPages = 5;

    public async Task<StartableWorkflows> GetStartableAsync(GitHubRepository repository, CancellationToken cancellationToken = default)
    {
        (string branch, bool canStart) = Read(repository, await GetAsync(repository, "", cancellationToken), root => (root.GetProperty("default_branch").GetString()!,
            // Missing for an account that GitHub says nothing about.
            !root.TryGetProperty("permissions", out JsonElement permissions) || permissions.TryGetProperty("push", out JsonElement push) && push.ValueKind == JsonValueKind.True));
        if (!canStart) throw new BuildsException(new(BuildsErrorKind.NoAccess, $"Starting workflows takes write access to {repository}, which the account signed in to gh doesn't have.", repository));
        Task<List<string>> branches = GetBranchesAsync(repository, cancellationToken);
        List<ManualWorkflow?> all = [];
        for (int page = 1; page <= MaxWorkflowPages && all.Count == (page - 1) * 100; page++)
            all.AddRange(Parse(repository, await GetAsync(repository, FormattableString.Invariant($"actions/workflows?per_page=100&page={page}"), cancellationToken), "workflows", item =>
                Text(item, "state") == "active" ? new ManualWorkflow(item.GetProperty("id").GetInt64(), Text(item, "name") ?? "", Text(item, "path") ?? "", []) : null));
        ManualWorkflow[] active = all
            // GitHub's own workflows, such as the one for Dependabot, have no file.
            .OfType<ManualWorkflow>().Where(workflow => workflow.Path.StartsWith(".github/workflows/", StringComparison.Ordinal)).ToArray();
        var found = new ManualWorkflow?[active.Length];
        await Parallel.ForEachAsync(Enumerable.Range(0, active.Length), new ParallelOptions { MaxDegreeOfParallelism = ConcurrentFiles, CancellationToken = cancellationToken },
            async (index, token) => found[index] = await ReadWorkflowAsync(repository, active[index], branch, token));
        ManualWorkflow[] workflows = await WithEnvironmentsAsync(repository, [.. found.OfType<ManualWorkflow>().OrderBy(workflow => workflow.Name, StringComparer.OrdinalIgnoreCase)], cancellationToken);
        return new(repository, branch, [branch, .. (await branches).Where(name => name != branch)], workflows);
    }

    public async Task<ManualWorkflow?> GetOnBranchAsync(GitHubRepository repository, ManualWorkflow workflow, string branch, CancellationToken cancellationToken = default) =>
        await ReadWorkflowAsync(repository, workflow, branch, cancellationToken) is { } found ? (await WithEnvironmentsAsync(repository, [found], cancellationToken))[0] : null;

    public async Task<long?> StartAsync(GitHubRepository repository, ManualWorkflow workflow, string branch, IReadOnlyDictionary<string, string> inputs, CancellationToken cancellationToken = default)
    {
        var values = new JsonObject();
        foreach ((string name, string value) in inputs) values[name] = value;
        var body = new JsonObject { ["ref"] = branch, ["inputs"] = values };
        // Enterprise servers may not know it yet, and refuse what they don't know.
        if (repository.Host == "github.com") body["return_run_details"] = true;
        Answer answer;
        try { answer = await SendAsync(repository, FormattableString.Invariant($"actions/workflows/{workflow.Id}/dispatches"), ["-X", "POST", "--input", "-"], cancellationToken, input: body.ToJsonString()); }
        catch (BuildsException error) when (error.Error.Kind == BuildsErrorKind.Unreachable)
        { throw new BuildsException(error.Error with { Message = error.Message + " The workflow may have started anyway; look at the list of builds before you try again." }) { Status = error.Status }; }
        if (answer.Body.Length == 0) return null;
        try
        {
            using JsonDocument document = JsonDocument.Parse(answer.Body);
            return document.RootElement.ValueKind == JsonValueKind.Object ? Integer(document.RootElement, "workflow_run_id") : null;
        }
        // It has started, whatever else the answer says.
        catch (JsonException) { return null; }
    }

    private async Task<ManualWorkflow?> ReadWorkflowAsync(GitHubRepository repository, ManualWorkflow workflow, string branch, CancellationToken cancellationToken)
    {
        string path = string.Join('/', workflow.Path.Split('/').Select(Uri.EscapeDataString));
        string text;
        try { text = await GetAsync(repository, $"contents/{path}?ref={Uri.EscapeDataString(branch)}", cancellationToken, "-H", "Accept: application/vnd.github.raw+json"); }
        catch (BuildsException error) when (error.Status == 404) { return null; }
        return WorkflowFile.ManualInputs(text) is { } inputs ? workflow with { Inputs = inputs } : null;
    }

    private async Task<List<string>> GetBranchesAsync(GitHubRepository repository, CancellationToken cancellationToken)
    {
        // The name of a branch can be typed as well.
        try { return Read(repository, await GetAsync(repository, "branches?per_page=100", cancellationToken), root => root.EnumerateArray().Select(item => Text(item, "name")).OfType<string>().ToList()); }
        catch (BuildsException) { return []; }
    }

    private async Task<ManualWorkflow[]> WithEnvironmentsAsync(GitHubRepository repository, ManualWorkflow[] workflows, CancellationToken cancellationToken)
    {
        if (!workflows.Any(workflow => workflow.Inputs.Any(input => input.Type == WorkflowInputType.Environment))) return workflows;
        List<string> names;
        try { names = Parse(repository, await GetAsync(repository, "environments?per_page=100", cancellationToken), "environments", item => Text(item, "name")).OfType<string>().ToList(); }
        catch (BuildsException) { return workflows; }
        // With a full page there can be others, and then any name is accepted.
        if (names.Count >= 100) return workflows;
        return [.. workflows.Select(workflow => workflow with { Inputs = [.. workflow.Inputs.Select(input => input.Type == WorkflowInputType.Environment ? input with { Options = names } : input)] })];
    }
}
