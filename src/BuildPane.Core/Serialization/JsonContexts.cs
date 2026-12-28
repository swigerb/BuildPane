using System.Text.Json;
using System.Text.Json.Serialization;
using BuildPane.Core.Ipc;
using BuildPane.Core.Models;

namespace BuildPane.Core.Serialization;

/// <summary>Files and command output that people read or edit.</summary>
[JsonSourceGenerationOptions(
    JsonSerializerDefaults.Web,
    WriteIndented = true,
    UseStringEnumConverter = true,
    AllowTrailingCommas = true,
    ReadCommentHandling = JsonCommentHandling.Skip,
    RespectNullableAnnotations = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(BuildPaneConfig))]
[JsonSerializable(typeof(DashboardSnapshot))]
[JsonSerializable(typeof(RunHistorySummary))]
[JsonSerializable(typeof(IReadOnlyList<JobExecution>))]
public sealed partial class DocumentJsonContext : JsonSerializerContext;

/// <summary>Compact single-line JSON: bridge frames, hook events and <c>daemon --json</c> log lines.</summary>
[JsonSourceGenerationOptions(
    JsonSerializerDefaults.Web,
    UseStringEnumConverter = true,
    RespectNullableAnnotations = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(BridgeMessage))]
[JsonSerializable(typeof(RelayGreeting))]
[JsonSerializable(typeof(HookEvent))]
[JsonSerializable(typeof(LogEntry))]
public sealed partial class WireJsonContext : JsonSerializerContext;
