using System.Text.Json.Serialization;
using BuildPane.Core.Abstractions;
using BuildPane.Core.Models;

namespace BuildPane.Core.Ipc;

public static class BridgeProtocol
{
    /// <summary>Raised for breaking changes only. Unknown properties are ignored, so adding some is not breaking.</summary>
    public const int Version = 1;

    /// <summary>
    /// Raised for additions a peer must know about before they are used, above all new enum values, which an older peer
    /// cannot read. Both sides announce theirs; peers from before revisions existed count as 0.
    /// </summary>
    public const int Revision = 3;

    /// <summary>First revision with <see cref="RunnerStatus.Paused"/> and the pause and resume commands.</summary>
    public const int PauseRevision = 1;

    /// <summary>First revision with the command that cancels one job.</summary>
    public const int CancelRevision = 2;

    /// <summary>First revision with the commands about processes of a job.</summary>
    public const int ProcessRevision = 3;

    /// <summary>Limits apply to the JSON payload and are checked before it is read.</summary>
    public const int MaxClientFrameBytes = 64 * 1024;
    public const int MaxServerFrameBytes = 4 * 1024 * 1024;
    public const string ShutdownReason = "The daemon is shutting down.";
    public const string FailureReason = "The daemon stopped unexpectedly.";
}

/// <summary>
/// First line that <c>buildpane relay</c> writes, after <see cref="Prefix"/>. Login scripts can print something before it.
/// The bytes after a line with <see cref="BridgeConnectStatus.Connected"/> are the daemon's.
/// </summary>
public sealed record RelayGreeting(BridgeConnectStatus Status, string AppVersion, string? Message = null)
{
    public const string Prefix = "buildpane-relay:";
}

[JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
[JsonDerivedType(typeof(HelloMessage), "hello")]
[JsonDerivedType(typeof(WelcomeMessage), "welcome")]
[JsonDerivedType(typeof(RejectedMessage), "rejected")]
[JsonDerivedType(typeof(SnapshotMessage), "snapshot")]
[JsonDerivedType(typeof(LogsMessage), "logs")]
[JsonDerivedType(typeof(CommandMessage), "command")]
[JsonDerivedType(typeof(CommandResultMessage), "commandResult")]
[JsonDerivedType(typeof(GoodbyeMessage), "goodbye")]
public abstract record BridgeMessage;

/// <summary>Client to server, first message.</summary>
public sealed record HelloMessage(int ProtocolVersion, string AppVersion, int Revision = 0) : BridgeMessage;

/// <summary>Answers a compatible <see cref="HelloMessage"/>.</summary>
public sealed record WelcomeMessage(int ProtocolVersion, string AppVersion, int Revision = 0) : BridgeMessage;

/// <summary>Sent before the server closes a connection it does not accept.</summary>
public sealed record RejectedMessage(int ProtocolVersion, string AppVersion, string Reason) : BridgeMessage;

public sealed record SnapshotMessage(DashboardSnapshot Snapshot) : BridgeMessage;

/// <param name="Dropped">Entries this client lost since the previous batch because it read too slowly.</param>
public sealed record LogsMessage(IReadOnlyList<LogEntry> Entries, int Dropped = 0) : BridgeMessage;

/// <param name="Id">Chosen by the client and echoed in the result.</param>
public sealed record CommandMessage(int Id, DashboardCommand Command) : BridgeMessage;

public sealed record CommandResultMessage(int Id, DashboardCommandResult Result) : BridgeMessage;

/// <summary>Server to client: supervision is ending on purpose.</summary>
public sealed record GoodbyeMessage(string Reason) : BridgeMessage;
