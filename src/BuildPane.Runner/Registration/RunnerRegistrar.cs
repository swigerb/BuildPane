using BuildPane.Core.Abstractions;
using BuildPane.Core.Models;

namespace BuildPane.Runner.Registration;

public sealed class RunnerRegistrar(IProcessRunner processes, ISecretRedactor redactor) : IRunnerRegistrar
{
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
            string message = redactor.Redact(result.StandardError + " " + result.StandardOutput).Trim();
            throw new BuildPaneException(string.IsNullOrWhiteSpace(message) ? $"Runner configuration exited with code {result.ExitCode}." : message);
        }
    }

    private static string Url(RunnerProfile profile) => profile.GitHubUrl.TrimEnd('/') + "/" + profile.Target;
}
