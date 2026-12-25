using BuildPane.Core.Abstractions;
using BuildPane.Core.Models;
using BuildPane.Core.Redaction;
using BuildPane.Runner.Registration;

namespace BuildPane.Tests.Runner;

public sealed class RunnerRegistrarTests
{
    [Fact]
    public async Task Keeps_tokens_out_of_arguments_and_redacts_process_failures()
    {
        var processes = new FakeProcesses();
        var registrar = new RunnerRegistrar(processes, new SecretRedactor());
        var profile = new RunnerProfile { Id = "r", Name = "R", Scope = RunnerScope.Repository, Target = "o/r", InstallDirectory = AppContext.BaseDirectory };
        var failure = await Assert.ThrowsAsync<BuildPaneException>(() => registrar.RegisterAsync(profile, new("my-secret-value"), true, TestContext.Current.CancellationToken));
        Assert.DoesNotContain("my-secret-value", string.Join(' ', processes.Spec!.Arguments));
        Assert.Equal("my-secret-value", processes.Spec.Environment["ACTIONS_RUNNER_INPUT_TOKEN"]);
        Assert.Equal("failed ***", failure.Message);
    }

    [Theory]
    [InlineData("401", false)]
    [InlineData("Forbidden", false)]
    [InlineData("NotFound", false)]
    [InlineData("Unauthorized", true)]
    [InlineData("403", true)]
    [InlineData("404", true)]
    public async Task Rejected_registration_and_removal_tokens_get_actionable_messages(string status, bool remove)
    {
        var processes = new FakeProcesses { Error = $"Http response code: {status} from 'POST https://api.github.com/actions/runner-registration' (Request Id: ABC)\nResponse status code does not indicate success: 404 (Not Found).\nAn error occurred: Response status code does not indicate success: 404 (Not Found)." };
        processes.Output = "\n--------------------------------------------------------------------------------\n|        ____ _ _   _   _       _          _        _   _                      |\n--------------------------------------------------------------------------------\n\n# Authentication\n";
        var registrar = new RunnerRegistrar(processes, new SecretRedactor());
        var profile = new RunnerProfile { Id = "r", Name = "R", Scope = RunnerScope.Repository, Target = "o/r", InstallDirectory = AppContext.BaseDirectory };
        var failure = await Assert.ThrowsAsync<BuildPaneException>(() => remove ?
            registrar.UnregisterAsync(profile, new("my-secret-value"), TestContext.Current.CancellationToken) :
            registrar.RegisterAsync(profile, new("my-secret-value"), false, TestContext.Current.CancellationToken));
        Assert.Equal($"GitHub rejected the {(remove ? "removal" : "registration")} token. It may be invalid or expired, or it may belong to a different repository or organization.", failure.Message);
    }

    [Theory]
    [InlineData("403", false, """{"message":"This organization has an IP allow list enabled.","documentation_url":"https://docs.github.com","status":"403"}""", "This organization has an IP allow list enabled.")]
    [InlineData("Forbidden", true, """{"message":"Organization policy blocks this operation.","status":"403"}""", "Organization policy blocks this operation.")]
    [InlineData("403", false, "Access denied by organization policy.", "Access denied by organization policy.")]
    [InlineData("403", false, """{"message":"Blocked: secret-value","documentation_url":"https://docs.github.com"}""", "Blocked: ***")]
    [InlineData("403", false, "{\n  \"message\": \"Organization policy blocks access.\",\n  \"status\": \"403\"\n}", "Organization policy blocks access.")]
    [InlineData("403", false, "{\n  \"details\":\n  {\n    \"rules\": [\n      {\"name\": \"ip\"}\n    ]\n  },\n  \"message\": \"Nested policy blocks secret-value.\"\n}", "Nested policy blocks ***.")]
    public async Task Forbidden_includes_github_reason_without_runner_noise_and_redacts_secrets(string status, bool remove, string body, string expected)
    {
        var processes = new FakeProcesses { Error = $"Http response code: {status} from 'POST https://api.github.com/actions/runner-registration' (Request Id: ABC)\n{body}\nResponse status code does not indicate success: 403 (Forbidden)." };
        var registrar = new RunnerRegistrar(processes, new SecretRedactor());
        var profile = new RunnerProfile { Id = "r", Name = "R", Scope = RunnerScope.Repository, Target = "o/r", InstallDirectory = AppContext.BaseDirectory };
        var failure = await Assert.ThrowsAsync<BuildPaneException>(() => remove ?
            registrar.UnregisterAsync(profile, new("secret-value"), TestContext.Current.CancellationToken) :
            registrar.RegisterAsync(profile, new("secret-value"), false, TestContext.Current.CancellationToken));
        Assert.Equal($"GitHub rejected the {(remove ? "removal" : "registration")} token. It may be invalid or expired, or it may belong to a different repository or organization.\nGitHub: {expected}", failure.Message.Replace(Environment.NewLine, "\n"));
        Assert.DoesNotContain("documentation_url", failure.Message);
        Assert.DoesNotContain("secret-value", failure.Message);
    }

    [Fact]
    public async Task Other_failures_keep_useful_lines_without_banner_or_section_and_stay_redacted()
    {
        var processes = new FakeProcesses { Error = "An error occurred: A runner exists with the same name R.\nFurther detail: secret-value\n   at Runner.Listener.Program.Main() in /runner/Program.cs:line 42", Output = "--------------------------------------------------------------------------------\n|        ____ _ _   _   _       _          _        _   _                      |\n--------------------------------------------------------------------------------\n# Runner Registration\n" };
        var registrar = new RunnerRegistrar(processes, new SecretRedactor());
        var profile = new RunnerProfile { Id = "r", Name = "R", Scope = RunnerScope.Repository, Target = "o/r", InstallDirectory = AppContext.BaseDirectory };
        var failure = await Assert.ThrowsAsync<BuildPaneException>(() => registrar.RegisterAsync(profile, new("secret-value"), false, TestContext.Current.CancellationToken));
        Assert.Equal("A runner exists with the same name R.\nFurther detail: ***", failure.Message.Replace(Environment.NewLine, "\n"));
    }

    [Fact]
    public async Task Unrelated_http_not_found_and_empty_output_do_not_claim_token_rejection()
    {
        var processes = new FakeProcesses { Error = "Http response code: NotFound from 'GET https://api.github.com/repos/o/r/actions/runners?name=R' (Request Id: ABC)\nResponse status code does not indicate success: 404 (Not Found)." };
        var registrar = new RunnerRegistrar(processes, new SecretRedactor());
        var profile = new RunnerProfile { Id = "r", Name = "R", Scope = RunnerScope.Repository, Target = "o/r", InstallDirectory = AppContext.BaseDirectory };
        var failure = await Assert.ThrowsAsync<BuildPaneException>(() => registrar.RegisterAsync(profile, new("my-secret-value"), false, TestContext.Current.CancellationToken));
        Assert.Equal("Http response code: NotFound from 'GET https://api.github.com/repos/o/r/actions/runners?name=R' (Request Id: ABC)", failure.Message);
        processes.Error = "Response status code does not indicate success: 404 (Not Found).";
        processes.Output = "\n# Authentication\n--------------------------------------------------------------------------------\n";
        failure = await Assert.ThrowsAsync<BuildPaneException>(() => registrar.RegisterAsync(profile, new("my-secret-value"), false, TestContext.Current.CancellationToken));
        Assert.Equal("Runner configuration exited with code 1.", failure.Message);
    }

    [Fact]
    public async Task Removal_without_token_keeps_unrelated_error_and_stdout_fallback()
    {
        var processes = new FakeProcesses { Error = "", Output = "Self-hosted runner registration\n# Runner removal\nA runner could not be removed: permission denied." };
        var registrar = new RunnerRegistrar(processes, new SecretRedactor());
        var profile = new RunnerProfile { Id = "r", Name = "R", Scope = RunnerScope.Repository, Target = "o/r", InstallDirectory = AppContext.BaseDirectory };
        var failure = await Assert.ThrowsAsync<BuildPaneException>(() => registrar.UnregisterAsync(profile, null, TestContext.Current.CancellationToken));
        Assert.Equal("A runner could not be removed: permission denied.", failure.Message);
    }

    [Fact]
    public async Task Token_words_in_a_runner_name_do_not_indicate_a_rejected_token()
    {
        var processes = new FakeProcesses { Error = "An error occurred: A runner exists with the same name invalid token." };
        var registrar = new RunnerRegistrar(processes, new SecretRedactor());
        var profile = new RunnerProfile { Id = "r", Name = "R", Scope = RunnerScope.Repository, Target = "o/r", InstallDirectory = AppContext.BaseDirectory };
        var failure = await Assert.ThrowsAsync<BuildPaneException>(() => registrar.RegisterAsync(profile, new("my-secret-value"), false, TestContext.Current.CancellationToken));
        Assert.Equal("A runner exists with the same name invalid token.", failure.Message);
    }

    private sealed class FakeProcesses : IProcessRunner
    {
        public ProcessSpec? Spec { get; private set; }
        public string Error { get; set; } = "failed my-secret-value";
        public string Output { get; set; } = "";
        public Task<ProcessResult> RunAsync(ProcessSpec spec, TimeSpan timeout, CancellationToken cancellationToken = default)
        {
            Spec = spec;
            return Task.FromResult(new ProcessResult(1, Output, Error));
        }
        public IManagedProcess Start(ProcessSpec spec) => throw new NotSupportedException();
        public int StartDetached(ProcessSpec spec) => throw new NotSupportedException();
    }
}
