using BuildPane.Core.Models;

namespace BuildPane.Core.Abstractions;

/// <summary>Per-user registration with the operating system. Never requires elevation.</summary>
public interface IStartupManager
{
    /// <summary>Modes supported by this operating system.</summary>
    IReadOnlyList<StartupMode> SupportedModes { get; }

    /// <summary>Replaces any existing registration, including one for the other mode.</summary>
    /// <exception cref="BuildPaneException">The mode is not supported here or registration failed.</exception>
    Task EnableAsync(StartupMode mode, CancellationToken cancellationToken = default);

    /// <summary>Idempotent. Does not stop a running daemon.</summary>
    Task DisableAsync(CancellationToken cancellationToken = default);

    Task<StartupStatus> GetStatusAsync(CancellationToken cancellationToken = default);
}
