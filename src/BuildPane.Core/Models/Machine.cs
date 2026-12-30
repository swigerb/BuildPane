namespace BuildPane.Core.Models;

/// <summary>Another machine to show, reached through <c>wsl.exe</c> or <c>ssh</c>. Exactly one of the two is set.</summary>
public sealed record MachineProfile
{
    /// <summary>Shown in front of its runners and used for <c>watch --machine</c>.</summary>
    public required string Name { get; init; }

    /// <summary>Name of a WSL distribution on this computer.</summary>
    public string? Wsl { get; init; }

    /// <summary>What <c>ssh</c> connects to: a host, <c>user@host</c>, or a name from <c>~/.ssh/config</c>.</summary>
    public string? Ssh { get; init; }

    /// <summary>Path of BuildPane on that machine, for when it is not on the <c>PATH</c> there.</summary>
    public string? Command { get; init; }

    /// <summary>Whether its runners can only be looked at from here. This prevents mistakes and is no protection against somebody who can use <c>ssh</c>.</summary>
    public bool ViewOnly { get; init; }
}

public enum MachineStatus
{
    /// <summary>Not tried yet.</summary>
    Connecting,
    Connected,

    /// <summary>The machine did not answer, refused the sign-in, or the connection was lost.</summary>
    Unreachable,

    /// <summary>A WSL distribution that is not running. It is never started only to look at it.</summary>
    Stopped,

    /// <summary>The machine answered, but no BuildPane daemon runs there.</summary>
    NoDaemon,
    NotInstalled,
    Incompatible,

    /// <summary>The daemon is there but does not accept this connection.</summary>
    Refused,
}
