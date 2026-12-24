using BuildPane.Core.Abstractions;
using BuildPane.Core.Models;

namespace BuildPane.Cli.Doctor.Checks;

public sealed class HookChecks(IConfigStore config, IHookManager hooks) : IDoctorCheck
{
    public string Name => "Job hook integrity";

    public async Task<DoctorResult> CheckAsync(CancellationToken cancellationToken = default)
    {
        BuildPaneConfig configuration = await config.LoadAsync(cancellationToken);
        if (configuration.Runners.Count == 0)
        {
            return new(Name, DoctorSeverity.Warning, "No runners configured.");
        }

        var failures = new List<string>();
        var warnings = new List<string>();
        foreach (RunnerProfile runner in configuration.Runners)
        {
            HookStatus status = await hooks.GetStatusAsync(runner, cancellationToken);
            if (status.State is HookInstallState.Damaged or HookInstallState.Overridden or HookInstallState.Unsupported)
            {
                failures.Add($"{runner.Name}: {status.State}{(status.Message is null ? "" : $": {status.Message}")}");
            }
            else if (status.State == HookInstallState.NotInstalled)
            {
                warnings.Add($"{runner.Name}: hooks not installed");
            }
            else if (status.State == HookInstallState.Outdated) warnings.Add($"{runner.Name}: {status.Message}");
            else if (status.ChainsExistingHooks)
            {
                warnings.Add($"{runner.Name}: {status.Message}");
            }
        }
        return failures.Count > 0 ? new(Name, DoctorSeverity.Failed, string.Join("; ", failures))
            : warnings.Count > 0 ? new(Name, DoctorSeverity.Warning, string.Join("; ", warnings))
            : new(Name, DoctorSeverity.Passed, "Hooks are intact. " + (configuration.Hooks.IgnoreChainedHookExitCode ? "Chained hook failures are ignored." : "Chained hook failures block jobs."));
    }
}
