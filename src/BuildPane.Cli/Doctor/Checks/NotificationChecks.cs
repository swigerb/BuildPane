using BuildPane.Core.Abstractions;
using BuildPane.Core.Models;

namespace BuildPane.Cli.Doctor.Checks;

public sealed class NotificationChecks(IConfigStore config, IDesktopNotifications desktop) : IDoctorCheck
{
    public string Name => "Desktop notifications";

    public async Task<DoctorResult> CheckAsync(CancellationToken cancellationToken = default)
    {
        NotificationSettings settings = (await config.LoadAsync(cancellationToken)).Notifications;
        bool enabled = settings.OnFailure || settings.OnComplete || settings.OnAlert;
        string? problem = await desktop.CheckAsync(cancellationToken);
        if (problem is not null) return new(Name, enabled ? DoctorSeverity.Warning : DoctorSeverity.Passed, (enabled ? "" : "Off, and not available here: ") + problem);
        return new(Name, DoctorSeverity.Passed, (enabled ? "On, and should work here." : "Off, but should work here. Turn them on under notifications in config.json.") +
            " Try 'buildpane doctor --test-notification'.");
    }
}
