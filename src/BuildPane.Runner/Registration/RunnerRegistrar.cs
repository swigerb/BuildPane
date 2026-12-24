using System.Text.RegularExpressions;
using BuildPane.Core.Abstractions;
using BuildPane.Core.Models;

namespace BuildPane.Runner.Registration;

public sealed class RunnerRegistrar(IProcessRunner processes, ISecretRedactor redactor) : IRunnerRegistrar
{
    private static readonly Regex HttpResponse = new(@"^\s*Http response code:\s*(?<status>Unauthorized|Forbidden|NotFound|401|403|404)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex TokenEndpoint = new(@"(?:/actions/runner-registration\b|/actions/runners/register\b)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex TokenError = new(@"(?:^\s*|[""']?(?:message|error)[""']?\s*[:=]\s*[""']?|An error occurred:\s*|Failed:\s*)(?:(?:invalid|expired|bad|incorrect|rejected|unauthorized|forbidden)\s+(?:(?:registration|removal|deletion|runner|access)\s+)?(?:token|credentials)\b|(?:token|credentials)\s+(?:is|are|was|were|has|have)\s+(?:invalid|expired|rejected|incorrect|not valid)\b|requires authentication\b)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public bool IsRegistered(RunnerProfile profile) => File.Exists(Path.Combine(profile.InstallDirectory, ".runner"));

    public async Task RegisterAsync(RunnerProfile profile, SecretValue registrationToken, bool replace, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(registrationToken);
        redactor.AddSecret(registrationToken.Reveal());
        List<string> arguments = ["configure", "--unattended", "--url", Url(profile), "--name", profile.Name, "--work", profile.WorkDirectory];
        if (profile.Labels.Count != 0) arguments.AddRange(["--labels", string.Join(',', profile.Labels)]);
        if (profile.RunnerGroup is not null) arguments.AddRange(["--runnergroup", profile.RunnerGroup]);
        if (profile.Ephemeral) arguments.Add("--ephemeral");
        if (replace) arguments.Add("--replace");
        await RunAsync(profile, arguments, registrationToken, cancellationToken);
    }

    public async Task UnregisterAsync(RunnerProfile profile, SecretValue? removalToken, CancellationToken cancellationToken = default)
    {
        if (removalToken is not null) redactor.AddSecret(removalToken.Reveal());
        await RunAsync(profile, removalToken is null ? ["remove", "--local"] : ["remove"], removalToken, cancellationToken);
    }

    private async Task RunAsync(RunnerProfile profile, List<string> arguments, SecretValue? token, CancellationToken cancellationToken)
    {
        bool windows = OperatingSystem.IsWindows();
        if (!windows && arguments[0] == "configure") arguments.RemoveAt(0);
        ProcessSpec spec = new(windows ? Path.Combine(profile.InstallDirectory, "bin", "Runner.Listener.exe") : Path.Combine(profile.InstallDirectory, "config.sh"), arguments)
        {
            WorkingDirectory = profile.InstallDirectory,
            Environment = token is null ? new Dictionary<string, string?>() : new Dictionary<string, string?> { ["ACTIONS_RUNNER_INPUT_TOKEN"] = token.Reveal() },
        };
        ProcessResult result = await processes.RunAsync(spec, TimeSpan.FromMinutes(2), cancellationToken);
        if (result.ExitCode != 0)
        {
            string[] errors = result.StandardError.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
            string[] output = result.StandardOutput.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
            if (token is not null && (errors.Concat(output).Any(line => TokenError.IsMatch(line)) ||
                errors.Concat(output).Any(line => HttpResponse.IsMatch(line) && TokenEndpoint.IsMatch(line))))
            {
                string kind = arguments[0] == "remove" ? "removal" : "registration";
                throw new BuildPaneException($"GitHub rejected the {kind} token. It may be invalid or expired, or it may belong to a different repository or organization.");
            }
            List<string> messages = [];
            foreach (string line in errors.Concat(output))
            {
                string clean = line.Trim();
                if (clean.Length == 0 || clean.StartsWith('#') || clean.StartsWith("√ ") || clean.StartsWith("✓ ") ||
                    clean.StartsWith('|') && clean.EndsWith('|') ||
                    clean.StartsWith("--------------------------------------------------------------------------------", StringComparison.Ordinal) ||
                    clean.StartsWith("Self-hosted runner", StringComparison.OrdinalIgnoreCase) ||
                    clean.StartsWith("Response status code does not indicate success", StringComparison.OrdinalIgnoreCase) ||
                    clean.StartsWith("at ", StringComparison.Ordinal) && clean.Contains(" in ", StringComparison.Ordinal) ||
                    clean.StartsWith("Failed: ", StringComparison.OrdinalIgnoreCase)) continue;
                if (clean.StartsWith("An error occurred: ", StringComparison.OrdinalIgnoreCase)) clean = clean["An error occurred: ".Length..];
                if (clean.StartsWith("Response status code does not indicate success", StringComparison.OrdinalIgnoreCase)) continue;
                if (clean.Length != 0 && !messages.Contains(clean, StringComparer.Ordinal)) messages.Add(clean);
            }
            if (messages.Count == 0)
                messages.AddRange(errors.Concat(output).Select(line => line.Trim())
                    .Where(line => line.StartsWith("Failed: ", StringComparison.OrdinalIgnoreCase)).Distinct(StringComparer.Ordinal));
            string message = redactor.Redact(string.Join(Environment.NewLine, messages));
            throw new BuildPaneException(string.IsNullOrWhiteSpace(message) ? $"Runner configuration exited with code {result.ExitCode}." : message);
        }
    }

    private static string Url(RunnerProfile profile) => profile.GitHubUrl.TrimEnd('/') + "/" + profile.Target;
}
