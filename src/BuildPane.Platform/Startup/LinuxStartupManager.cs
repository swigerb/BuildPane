using System.Text;
using BuildPane.Core.Abstractions;
using BuildPane.Core.Models;

namespace BuildPane.Platform.Startup;

public sealed class LinuxStartupManager(IProcessRunner processes, IAppPaths paths, LaunchCommand launch, string? userHome = null,
    ISupervisorLock? supervisorLock = null) : IStartupManager
{
    internal const string Unit = "buildpane.service";
    public IReadOnlyList<StartupMode> SupportedModes => [StartupMode.Background];
    private string DirectoryPath => userHome is null && Environment.GetEnvironmentVariable("XDG_CONFIG_HOME") is { Length: > 0 } xdg
        ? Path.Combine(xdg, "systemd", "user") : Path.Combine(StartupHelpers.Home(userHome), ".config", "systemd", "user");
    private string UnitPath => Path.Combine(DirectoryPath, Unit);

    public async Task EnableAsync(StartupMode mode, CancellationToken cancellationToken = default)
    {
        if (mode != StartupMode.Background) throw new BuildPaneException("Linux startup supports only --mode background.");
        paths.EnsureCreated();
        StartupHelpers.PrivateDirectory(DirectoryPath);
        string file = UnitPath + "." + Guid.NewGuid().ToString("N");
        try
        {
            await File.WriteAllTextAsync(file, BuildUnit(launch), cancellationToken);
            File.Move(file, UnitPath, true);
            await StartupHelpers.RunAsync(processes, "systemctl", ["--user", "daemon-reload"], cancellationToken);
            await StartupHelpers.RunAsync(processes, "systemctl", ["--user", "enable", "--now", Unit], cancellationToken);
        }
        finally { if (File.Exists(file)) File.Delete(file); }
    }

    public async Task DisableAsync(CancellationToken cancellationToken = default)
    {
        if (File.Exists(UnitPath))
        {
            await StartupHelpers.RunAsync(processes, "systemctl", ["--user", "disable", Unit], cancellationToken, optional: true);
            File.Delete(UnitPath);
            await StartupHelpers.RunAsync(processes, "systemctl", ["--user", "daemon-reload"], cancellationToken);
        }
    }

    public async Task<StartupStatus> GetStatusAsync(CancellationToken cancellationToken = default)
    {
        if (!File.Exists(UnitPath)) return new StartupStatus(false, null, true);
        var enabled = await StartupHelpers.RunAsync(processes, "systemctl", ["--user", "is-enabled", Unit], cancellationToken, optional: true);
        bool isEnabled = enabled.ExitCode == 0 && enabled.StandardOutput.Trim() == "enabled";
        if (!isEnabled) return new StartupStatus(false, null, true, "The unit exists but is disabled.");
        var active = await StartupHelpers.RunAsync(processes, "systemctl", ["--user", "is-active", Unit], cancellationToken, optional: true);
        bool healthy = active.ExitCode == 0 && active.StandardOutput.Trim() == "active";
        if (!healthy && active.StandardOutput.Trim().StartsWith("activating", StringComparison.Ordinal) && supervisorLock?.IsHeld() == true)
            return new StartupStatus(true, StartupMode.Background, true,
                "The startup service is waiting to retry because a local watch is supervising this home. Close the watch to let the service take over.", true);
        return new StartupStatus(true, StartupMode.Background, healthy, healthy ? null :
            "The unit is enabled but not active. At boot without a login session, use loginctl enable-linger.");
    }

    internal static string BuildUnit(LaunchCommand launch)
    {
        var result = new StringBuilder("[Unit]\nDescription=BuildPane\nStartLimitIntervalSec=0\n\n[Service]\nType=simple\nExecStart=");
        result.AppendJoin(' ', StartupHelpers.Command(launch, "daemon").Select(value => StartupHelpers.QuoteSystemd(value)));
        result.Append("\nKillMode=mixed\nTimeoutStopSec=45\nRestart=on-failure\nRestartSec=10\nRestartPreventExitStatus=78\n");
        foreach (var (key, value) in StartupHelpers.ServiceEnvironmentValues())
            result.Append("Environment=").Append(StartupHelpers.QuoteSystemd(key + "=" + value, expandVariables: false)).Append('\n');
        return result.Append("\n[Install]\nWantedBy=default.target\n").ToString();
    }
}
