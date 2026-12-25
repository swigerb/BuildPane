namespace BuildPane.Core.Models;

public enum StartupMode
{
    /// <summary>Opens a terminal with the dashboard at login.</summary>
    Interactive,

    /// <summary>Runs the daemon without a window.</summary>
    Background,
}

/// <param name="Mode">Null when disabled.</param>
/// <param name="IsHealthy">False when registered but broken, for example pointing at a moved executable.</param>
public sealed record StartupStatus(bool IsEnabled, StartupMode? Mode, bool IsHealthy, string? Detail = null, bool? WaitingForLocalWatch = null);

/// <summary>How to run this BuildPane again: the executable, plus the assembly path when hosted by <c>dotnet</c>.</summary>
public sealed record LaunchCommand(string FileName, IReadOnlyList<string> LeadingArguments);
