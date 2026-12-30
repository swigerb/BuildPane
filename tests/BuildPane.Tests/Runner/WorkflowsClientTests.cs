using System.Text.Json;
using BuildPane.Core.Abstractions;
using BuildPane.Core.Models;
using BuildPane.Core.Redaction;
using BuildPane.Runner.Builds;

namespace BuildPane.Tests.Runner;

public sealed class WorkflowsClientTests
{
    private const string Repo = "{\"default_branch\":\"main\",\"permissions\":{\"push\":true}}";
    private const string AllTypes = """
        name: Release
        "on":
          push:
          workflow_dispatch:
            inputs:
              version: { description: "What to release", required: true }
              dry-run:
                type: boolean
                default: True
              channel:
                type: choice
                required: true
                default: beta
                options: [stable, beta, 3]
              count: { type: number, default: 2 }
              target: { type: environment }
              empty:
        jobs: {}
        """;

    private static readonly GitHubRepository Api = GitHubRepository.TryParse("octo/api", out var api) ? api : throw new InvalidOperationException();
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private readonly Gh gh = new();
    private readonly GitHubBuildsClient client;

    public WorkflowsClientTests()
    {
        client = new(gh, new SecretRedactor(), TimeProvider.System);
        gh.Answers["repos/octo/api"] = (200, Repo);
        gh.Answers["branches?"] = (200, "[{\"name\":\"feature/x\"},{\"name\":\"main\"}]");
        gh.Answers["actions/workflows?"] = (200, JsonSerializer.Serialize(new
        {
            workflows = new object[]
            {
                new { id = 1, name = "Release", path = ".github/workflows/release.yml", state = "active" },
                new { id = 2, name = "CI", path = ".github/workflows/ci.yml", state = "active" },
                new { id = 3, name = "Old", path = ".github/workflows/old.yml", state = "disabled_manually" },
                new { id = 4, name = "Dependabot", path = "dynamic/dependabot/dependabot-updates", state = "active" },
                new { id = 5, name = "Gone", path = ".github/workflows/gone.yml", state = "active" },
            },
        }));
        gh.Answers["release.yml?ref=main"] = (200, AllTypes);
        gh.Answers["ci.yml?ref=main"] = (200, "on: [push, pull_request]");
        gh.Answers["gone.yml?ref=main"] = (404, "{\"message\":\"Not Found\"}");
        gh.Answers["environments?"] = (200, "{\"environments\":[{\"name\":\"production\"},{\"name\":\"test\"}]}");
    }

    [Fact]
    public async Task Only_workflows_with_a_manual_trigger_are_listed_with_every_kind_of_input()
    {
        StartableWorkflows found = await client.GetStartableAsync(Api, Token);
        Assert.Equal("main", found.DefaultBranch);
        Assert.Equal(["main", "feature/x"], found.Branches);
        ManualWorkflow release = Assert.Single(found.Workflows);
        Assert.Equal((1, "Release", "release.yml"), (release.Id, release.Name, release.File));
        Assert.Equal(["version", "dry-run", "channel", "count", "target", "empty"], release.Inputs.Select(input => input.Name));
        Assert.Equal([WorkflowInputType.Text, WorkflowInputType.Boolean, WorkflowInputType.Choice, WorkflowInputType.Number, WorkflowInputType.Environment, WorkflowInputType.Text], release.Inputs.Select(input => input.Type));
        Assert.Equal([null, "true", "beta", "2", null, null], release.Inputs.Select(input => input.Default));
        Assert.Equal([true, false, true, false, false, false], release.Inputs.Select(input => input.Required));
        Assert.Equal(["stable", "beta", "3"], release.Inputs[2].Options);
        Assert.Equal(["production", "test"], release.Inputs[4].Options);
        Assert.Equal("What to release", release.Inputs[0].Description);
    }

    [Fact]
    public async Task Another_branch_can_have_other_inputs_or_none()
    {
        ManualWorkflow release = (await client.GetStartableAsync(Api, Token)).Workflows[0];
        gh.Answers["release.yml?ref=feature%2Fx"] = (200, "on: workflow_dispatch");
        gh.Answers["release.yml?ref=missing"] = (404, "{\"message\":\"No commit found for the ref missing\"}");
        Assert.Empty((await client.GetOnBranchAsync(Api, release, "feature/x", Token))!.Inputs);
        Assert.Null(await client.GetOnBranchAsync(Api, release, "missing", Token));
    }

    [Fact]
    public async Task Starting_sends_branch_and_inputs_over_standard_input()
    {
        ManualWorkflow release = (await client.GetStartableAsync(Api, Token)).Workflows[0];
        gh.Answers["actions/workflows/1/dispatches"] = (200, "{\"workflow_run_id\":77}");
        Assert.Equal(77, await client.StartAsync(Api, release, "feature/x", new Dictionary<string, string> { ["version"] = "1 \"x\"" }, Token));
        ProcessSpec call = gh.Calls[^1];
        Assert.Equal(["api", "--include", "--hostname", "github.com", "-X", "POST", "--input", "-", "repos/octo/api/actions/workflows/1/dispatches"], call.Arguments);
        using JsonDocument body = JsonDocument.Parse(call.StandardInput!);
        Assert.Equal("feature/x", body.RootElement.GetProperty("ref").GetString());
        Assert.Equal("1 \"x\"", body.RootElement.GetProperty("inputs").GetProperty("version").GetString());
        Assert.True(body.RootElement.GetProperty("return_run_details").GetBoolean());
        gh.Answers["actions/workflows/1/dispatches"] = (502, "");
        Assert.Contains("may have started anyway", (await Assert.ThrowsAsync<BuildsException>(() => client.StartAsync(Api, release, "main", new Dictionary<string, string>(), Token))).Message);
        gh.Answers["actions/workflows/1/dispatches"] = (204, "");
        Assert.Null(await client.StartAsync(Api, release, "main", new Dictionary<string, string>(), Token));
        gh.Answers["actions/workflows/1/dispatches"] = (422, "{\"message\":\"Unexpected inputs provided: [\\\"x\\\"]\"}");
        Assert.Contains("Unexpected inputs", (await Assert.ThrowsAsync<BuildsException>(() => client.StartAsync(Api, release, "main", new Dictionary<string, string>(), Token))).Message);
    }

    [Fact]
    public async Task Missing_rights_are_explained()
    {
        gh.Answers["repos/octo/api"] = (200, Repo.Replace("true", "false", StringComparison.Ordinal));
        BuildsException error = await Assert.ThrowsAsync<BuildsException>(() => client.GetStartableAsync(Api, Token));
        Assert.Equal(BuildsErrorKind.NoAccess, error.Error.Kind);
        Assert.Contains("write access to octo/api", error.Message);
        gh.Answers["repos/octo/api"] = (200, Repo);
        gh.Answers["environments?"] = (403, "{\"message\":\"no\"}");
        gh.Answers["branches?"] = (403, "{\"message\":\"no\"}");
        StartableWorkflows found = await client.GetStartableAsync(Api, Token);
        Assert.Empty(found.Workflows[0].Inputs[4].Options);
        Assert.Equal(["main"], found.Branches);
    }

    [Theory]
    [InlineData("on: workflow_dispatch", 0)]
    [InlineData("on:\n  - workflow_dispatch\n  - push", 0)]
    [InlineData("on:\n  workflow_dispatch:\n", 0)]
    [InlineData("on:\n  workflow_dispatch: {}\n", 0)]
    [InlineData("x: &i { inputs: { a: { default: 1 }, b: } }\non:\n  workflow_dispatch: *i\n", 2)]
    [InlineData("on: push", null)]
    [InlineData("on: { workflow_call: { inputs: { a: } } }", null)]
    [InlineData("jobs: {}", null)]
    [InlineData("", null)]
    [InlineData("- a", null)]
    [InlineData("on: [", null)]
    [InlineData("on: push\non: workflow_dispatch", null)]
    [InlineData("a: *missing", null)]
    public void The_manual_trigger_is_found_in_every_form(string text, int? inputs) => Assert.Equal(inputs, WorkflowFile.ManualInputs(text)?.Count);

    [Fact]
    public void A_file_that_is_nested_too_deeply_is_not_read() =>
        Assert.Null(WorkflowFile.ManualInputs("on: workflow_dispatch\nx: " + new string('[', 50_000) + new string(']', 50_000)));

    [Fact]
    public void Aliases_that_multiply_do_not_take_forever() =>
        Assert.Null(WorkflowFile.ManualInputs("on: workflow_dispatch\na0: &a0 [x]\n" + string.Concat(Enumerable.Range(1, 60).Select(level => $"a{level}: &a{level} [*a{level - 1}, *a{level - 1}]\n")) + "? *a60\n: x\n"));

    [Fact]
    public async Task Workflows_after_the_first_page_are_found()
    {
        gh.Answers["actions/workflows?per_page=100&page=1"] = (200, JsonSerializer.Serialize(new { workflows = Enumerable.Range(100, 100).Select(id => new { id, name = "Old", path = $".github/workflows/old{id}.yml", state = "disabled_manually" }) }));
        gh.Answers["actions/workflows?per_page=100&page=2"] = gh.Answers["actions/workflows?"];
        gh.Answers.Remove("actions/workflows?");
        Assert.Equal("Release", Assert.Single((await client.GetStartableAsync(Api, Token)).Workflows).Name);
    }

    [Fact]
    public void Environments_have_no_case() =>
        Assert.Null(new WorkflowInput("x", WorkflowInputType.Environment) { Options = ["Production"] }.Check("production"));

    [Theory]
    [InlineData(WorkflowInputType.Boolean, "yes", false)]
    [InlineData(WorkflowInputType.Boolean, "false", true)]
    [InlineData(WorkflowInputType.Number, "1.5", true)]
    [InlineData(WorkflowInputType.Number, "one", false)]
    [InlineData(WorkflowInputType.Choice, "a", true)]
    [InlineData(WorkflowInputType.Choice, "A", false)]
    [InlineData(WorkflowInputType.Text, "", false)]
    public void Values_are_checked(WorkflowInputType type, string value, bool valid) =>
        Assert.Equal(valid, new WorkflowInput("x", type) { Required = true, Options = type == WorkflowInputType.Choice ? ["a", "b"] : [] }.Check(value) is null);

    private sealed class Gh : IProcessRunner
    {
        internal Dictionary<string, (int Status, string Body)> Answers { get; } = [];
        internal List<ProcessSpec> Calls { get; } = [];
        public Task<ProcessResult> RunAsync(ProcessSpec spec, TimeSpan timeout, CancellationToken cancellationToken = default)
        {
            lock (Calls) Calls.Add(spec);
            string path = spec.Arguments[^1];
            (int status, string body) = Answers.TryGetValue(path, out var exact) ? exact : Answers.First(pair => pair.Key != "repos/octo/api" && path.Contains(pair.Key, StringComparison.Ordinal)).Value;
            return Task.FromResult(new ProcessResult(status < 300 ? 0 : 1, $"HTTP/2.0 {status} X\r\n\r\n{body}", ""));
        }
        public IManagedProcess Start(ProcessSpec spec) => throw new NotSupportedException();
        public int StartDetached(ProcessSpec spec) => throw new NotSupportedException();
    }
}
