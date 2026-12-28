using System.ComponentModel;
using System.Text.Json;
using BuildPane.Core.Abstractions;
using BuildPane.Core.Models;
using BuildPane.Core.Redaction;
using BuildPane.Runner.Builds;

namespace BuildPane.Tests.Runner;

public sealed class RepositoryDiscoveryTests
{
    [Theory]
    [InlineData("runs-on: ubuntu-latest", SelfHostedUse.No, "")]
    [InlineData("runs-on: [windows-2025, macos-15-intel, ubuntu-24.04-arm]", SelfHostedUse.No, "")]
    [InlineData("runs-on: self-hosted", SelfHostedUse.Yes, "self-hosted")]
    [InlineData("runs-on: self-hosted # the big one", SelfHostedUse.Yes, "self-hosted")]
    [InlineData("runs-on: [self-hosted, 'gpu', \"Linux\"]", SelfHostedUse.Yes, "gpu,Linux,self-hosted")]
    [InlineData("runs-on: [\n        self-hosted,\n        gpu\n      ]\n    steps: []", SelfHostedUse.Yes, "gpu,self-hosted")]
    [InlineData("runs-on:\n      - self-hosted\n      - gpu\n    steps:\n      - uses: x", SelfHostedUse.Yes, "gpu,self-hosted")]
    [InlineData("runs-on:\n    - self-hosted\n    - gpu\n    steps:\n      - uses: x", SelfHostedUse.Yes, "gpu,self-hosted")]
    [InlineData("runs-on:\n      group: big\n      labels: [self-hosted, gpu]", SelfHostedUse.Yes, "gpu,self-hosted")]
    [InlineData("runs-on:\n      group: big\n      labels:\n        - gpu", SelfHostedUse.Yes, "gpu")]
    [InlineData("runs-on: { group: big, labels: gpu }", SelfHostedUse.Yes, "gpu")]
    [InlineData("runs-on:\n      group: big", SelfHostedUse.Possible, "")]
    [InlineData("runs-on: my-machine", SelfHostedUse.Yes, "my-machine")]
    [InlineData("runs-on: ${{ matrix.os }}\n    strategy:\n      matrix:\n        os: [ubuntu-latest, windows-latest]", SelfHostedUse.No, "")]
    [InlineData("runs-on: ${{ matrix.os }}\n    strategy:\n      matrix:\n        os: [ubuntu-latest, self-hosted]", SelfHostedUse.Yes, "")]
    [InlineData("runs-on: ${{ matrix.os }}\n    strategy:\n      matrix: ${{ fromJSON(needs.plan.outputs.matrix) }}", SelfHostedUse.Possible, "")]
    [InlineData("runs-on: ${{ vars.RUNNER || 'ubuntu-latest' }}", SelfHostedUse.Possible, "")]
    [InlineData("runs-on: ${{ inputs.own && 'self-hosted' || 'ubuntu-latest' }}", SelfHostedUse.Yes, "")]
    [InlineData("runs-on: ${{ fromJSON('[\"self-hosted\", \"gpu\"]') }}", SelfHostedUse.Yes, "")]
    [InlineData("runs-on: [self-hosted, \"${{ inputs.size }}\"]", SelfHostedUse.Yes, "self-hosted")]
    [InlineData("runs-on: ubuntu-latest\n    # runs-on: self-hosted\n    steps:\n      - run: |\n          runs-on: self-hosted\n          echo self-hosted\n      - run: echo done", SelfHostedUse.No, "")]
    [InlineData("runs-on: ${{ matrix.os }}-latest", SelfHostedUse.No, "")]
    [InlineData("runs-on: ubuntu-${{ matrix.version }}", SelfHostedUse.No, "")]
    [InlineData("runs-on: linux-${{ matrix.arch }}", SelfHostedUse.Possible, "")]
    [InlineData("name: Deploy to the self-hosted server\n    runs-on: ubuntu-latest\n    steps:\n      - run: echo self-hosted", SelfHostedUse.No, "")]
    [InlineData("runs-on: ${{ matrix.os }}\n    strategy:\n      matrix:\n        os: [ubuntu-latest]\n    name: self-hosted", SelfHostedUse.No, "")]
    [InlineData("runs-on: ${{ matrix.os }}\n    strategy:\n      matrix:\n        include:\n          - os: self-hosted", SelfHostedUse.Yes, "")]
    [InlineData("runs-on: ${{ matrix.os }}\n    strategy: { matrix: { os: [self-hosted, ubuntu-latest] } }", SelfHostedUse.Yes, "")]
    [InlineData("runs-on: ${{ matrix.os }}\n    strategy: { matrix: \"${{ fromJSON(needs.a.outputs.b) }}\" }", SelfHostedUse.Possible, "")]
    [InlineData("name: self-hosted is only a word here", SelfHostedUse.No, "")]
    [InlineData("runs-on:", SelfHostedUse.No, "")]
    [InlineData("runs-on: [", SelfHostedUse.No, "")]
    public void Reads_what_a_job_runs_on(string job, SelfHostedUse use, string labels)
    {
        foreach (string newLine in new[] { "\n", "\r\n" })
        {
            (SelfHostedUse found, IReadOnlyList<string> names) = WorkflowRunners.Read(("on: push\njobs:\n  build:\n    " + job).ReplaceLineEndings(newLine));
            Assert.Equal(use, found);
            Assert.Equal(labels, string.Join(',', names));
        }
    }

    [Fact]
    public async Task Finds_repositories_over_several_pages()
    {
        var gh = new Gh(
            Page("c1", Node("me/plain", null), Node("me/hosted", "runs-on: ubuntu-latest"), Node("me/api", "runs-on: [self-hosted, gpu]", visibility: "PUBLIC")),
            Page(null, Node("org/web", "runs-on: ${{ vars.R }}", admin: false), Node("me/off", "runs-on: self-hosted", disabled: true), "null"), Page(null));
        DiscoveryResult result = await gh.FindAsync(200);
        Assert.Equal(["me/api", "org/web"], result.Repositories.Select(item => item.Repository.ToString()));
        Assert.Equal((RepositoryVisibility.Public, true, SelfHostedUse.Yes, "gpu,self-hosted"),
            (result.Repositories[0].Visibility, result.Repositories[0].CanAdminister, result.Repositories[0].Use, string.Join(',', result.Repositories[0].Labels)));
        Assert.Equal((RepositoryVisibility.Private, false, SelfHostedUse.Possible), (result.Repositories[1].Visibility, result.Repositories[1].CanAdminister, result.Repositories[1].Use));
        Assert.Equal((6, false, null), (result.Checked, result.More, result.Problem));
        Assert.DoesNotContain(gh.Commands[0], argument => argument.StartsWith("after=", StringComparison.Ordinal));
        Assert.Contains("after=c1", gh.Commands[1]);
        Assert.All(gh.Commands.SelectMany(command => command), argument => Assert.DoesNotContain(argument, character => character is '"' or '\n'));
    }

    [Fact]
    public async Task Own_repositories_are_checked_before_those_of_others()
    {
        var gh = new Gh(Page("c1", Node("me/a", "runs-on: self-hosted")), Page(null, Node("me/old", "runs-on: self-hosted")), Page("c2", Node("org/b", "runs-on: self-hosted", admin: false)));
        DiscoveryResult result = await gh.FindAsync(3);
        Assert.Equal(["me/a", "me/old", "org/b"], result.Repositories.Select(item => item.Repository.ToString()));
        Assert.Equal((3, true, null), (result.Checked, result.More, result.Problem));
        Assert.All(gh.Commands.Take(2), command => Assert.Equal(["relations[]=OWNER"], command.Where(IsRelation)));
        Assert.Equal(["relations[]=COLLABORATOR", "relations[]=ORGANIZATION_MEMBER"], gh.Commands[2].Where(IsRelation));
        Assert.DoesNotContain(gh.Commands[2], argument => argument.StartsWith("after=", StringComparison.Ordinal));

        static bool IsRelation(string argument) => argument.StartsWith("relations", StringComparison.Ordinal);
    }

    [Fact]
    public async Task Stops_at_the_limit_and_says_that_there_are_more()
    {
        var gh = new Gh(Page("c1", Node("me/a", "runs-on: self-hosted"), Node("me/b", null)), Page("c2", Node("me/c", null)));
        DiscoveryResult result = await gh.FindAsync(3);
        Assert.Equal((3, true, null), (result.Checked, result.More, result.Problem));
        Assert.Contains("first=3", gh.Commands[0]);
        Assert.Contains("first=1", gh.Commands[1]);
    }

    [Fact]
    public async Task What_was_found_is_kept_when_a_later_page_fails()
    {
        var gh = new Gh(Page("c1", Node("me/a", "runs-on: self-hosted")), new ProcessResult(1, """{"errors":[{"type":"RATE_LIMITED","message":"API rate limit exceeded for user ID 1."}]}""", "gh: API rate limit exceeded for user ID 1."));
        DiscoveryResult result = await gh.FindAsync(200);
        Assert.Single(result.Repositories);
        Assert.True(result.More);
        Assert.Contains("request limit", result.Problem);
    }

    [Fact]
    public async Task Own_repositories_are_kept_when_those_of_others_fail()
    {
        var down = new ProcessResult(1, "", "gh: HTTP 502");
        DiscoveryResult result = await new Gh(Page(null, Node("me/a", "runs-on: self-hosted")), down, down).FindAsync(200);
        Assert.Single(result.Repositories);
        Assert.True(result.More);
        Assert.Contains("HTTP 502", result.Problem);
    }

    [Fact]
    public async Task A_page_that_is_too_much_for_GitHub_is_asked_for_in_smaller_parts()
    {
        var gh = new Gh(new ProcessResult(1, "<html>", "gh: HTTP 502"), Page(null, Node("me/a", "runs-on: self-hosted")), Page(null));
        Assert.Single((await gh.FindAsync(200)).Repositories);
        Assert.Contains("first=" + RepositoryDiscovery.SmallPageSize, gh.Commands[1]);

        var down = new Gh(new ProcessResult(1, "", "gh: HTTP 502"), new ProcessResult(1, "", "gh: HTTP 502"));
        Assert.Contains("HTTP 502", (await Assert.ThrowsAnyAsync<BuildPaneException>(() => down.FindAsync(200))).Message);
        Assert.Equal(2, down.Commands.Count);
    }

    [Fact]
    public async Task Partial_answers_are_used_and_reported()
    {
        ProcessResult page = Page(null, Node("me/a", "runs-on: self-hosted"), "null");
        var gh = new Gh(page with { ExitCode = 1, StandardOutput = page.StandardOutput[..^1] + ""","errors":[{"message":"Resource protected by organization SAML enforcement."}]}""" }, Page(null));
        DiscoveryResult result = await gh.FindAsync(200);
        Assert.Single(result.Repositories);
        Assert.Contains("SAML", result.Problem);
    }

    [Fact]
    public async Task Explains_a_missing_or_signed_out_gh()
    {
        Assert.Contains("not installed", (await Assert.ThrowsAnyAsync<BuildPaneException>(() => new Gh().FindAsync(200))).Message);
        Assert.Contains("gh auth login", (await Assert.ThrowsAnyAsync<BuildPaneException>(() => new Gh(new ProcessResult(4, "", "To get started with GitHub CLI")).FindAsync(200))).Message);
        Assert.Contains("gh auth login", (await Assert.ThrowsAnyAsync<BuildPaneException>(() => new Gh(new ProcessResult(1, "{}", "gh: Bad credentials (HTTP 401)")).FindAsync(200))).Message);
        Assert.Contains("unexpected", (await Assert.ThrowsAnyAsync<BuildPaneException>(() => new Gh(new ProcessResult(0, """{"data":{"viewer":{}}}""", "")).FindAsync(200))).Message);
    }

    private static string Node(string name, string? job, string visibility = "PRIVATE", bool admin = true, bool disabled = false) =>
        $$"""{"nameWithOwner":"{{name}}","visibility":"{{visibility}}","viewerCanAdminister":{{(admin ? "true" : "false")}},"isDisabled":{{(disabled ? "true" : "false")}},"object":{{(job is null ? "null"
            : """{"entries":[{"name":"notes.md","object":{"text":"runs-on: self-hosted"}},{"name":"folder.yml","object":{}},{"name":"large.yml","object":{"text":null}},{"name":"ci.yml","object":{"text":""" +
              JsonSerializer.Serialize("jobs:\n  a:\n    " + job) + "}}]}")}}}""";

    private static ProcessResult Page(string? next, params string[] nodes) =>
        new(0, $$"""{"data":{"viewer":{"repositories":{"pageInfo":{"hasNextPage":{{(next is null ? "false" : "true")}},"endCursor":"{{next}}"},"nodes":[{{string.Join(',', nodes)}}]""" + "}}}}", "");

    private sealed class Gh(params ProcessResult[] answers) : IProcessRunner
    {
        internal List<IReadOnlyList<string>> Commands { get; } = [];
        internal Task<DiscoveryResult> FindAsync(int limit) => new RepositoryDiscovery(this, new SecretRedactor()).FindAsync("https://github.com", limit, TestContext.Current.CancellationToken);

        public Task<ProcessResult> RunAsync(ProcessSpec spec, TimeSpan timeout, CancellationToken cancellationToken = default)
        {
            if (answers.Length == 0) throw new Win32Exception(2);
            Commands.Add(spec.Arguments);
            return Task.FromResult(answers[Commands.Count - 1]);
        }

        public IManagedProcess Start(ProcessSpec spec) => throw new NotSupportedException();
        public int StartDetached(ProcessSpec spec) => throw new NotSupportedException();
    }
}
