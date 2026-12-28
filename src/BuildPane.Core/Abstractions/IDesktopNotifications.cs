namespace BuildPane.Core.Abstractions;

/// <summary>Notifications of the operating system's desktop. Expects plain, redacted text without control characters.</summary>
public interface IDesktopNotifications
{
    /// <summary>Null when this process can probably show notifications, otherwise why it cannot.</summary>
    Task<string?> CheckAsync(CancellationToken cancellationToken = default);

    /// <summary>Null when the system accepted the notification, otherwise why it did not. The user's settings may still hide it.</summary>
    Task<string?> SendAsync(string title, string detail, CancellationToken cancellationToken = default);
}
