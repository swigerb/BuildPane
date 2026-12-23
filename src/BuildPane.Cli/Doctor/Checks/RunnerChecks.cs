using BuildPane.Core.Abstractions;
using BuildPane.Core.Models;

namespace BuildPane.Cli.Doctor.Checks;

public sealed class RunnerChecks(IConfigStore config) : IDoctorCheck
{
    public string Name => "Runner binaries and permissions";

    public async Task<DoctorResult> CheckAsync(CancellationToken cancellationToken = default)
    {
        BuildPaneConfig configuration = await config.LoadAsync(cancellationToken);
        if (configuration.Runners.Count == 0)
        {
            return new(Name, DoctorSeverity.Warning, "No runners configured.");
        }

        var failures = new List<string>();
        foreach (RunnerProfile runner in configuration.Runners)
        {
            string binary = Path.Combine(runner.InstallDirectory, "bin",
                OperatingSystem.IsWindows() ? "Runner.Listener.exe" : "Runner.Listener");
            if (!File.Exists(binary))
            {
                failures.Add($"{runner.Name}: listener binary is missing");
                continue;
            }
            if (!File.Exists(Path.Combine(runner.InstallDirectory, ".runner")))
            {
                failures.Add($"{runner.Name}: not registered");
            }
            if (!OperatingSystem.IsWindows() && (File.GetUnixFileMode(binary) & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) == 0)
            {
                failures.Add($"{runner.Name}: listener is not executable");
            }
            if (OperatingSystem.IsWindows())
            {
                using FileStream stream = File.Open(binary, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            }
        }
        return failures.Count == 0 ? new(Name, DoctorSeverity.Passed, $"{configuration.Runners.Count} runner(s) ready.")
            : new(Name, DoctorSeverity.Failed, string.Join("; ", failures));
    }
}
