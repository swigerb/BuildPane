using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using BuildPane.Cli.Commands;
using BuildPane.Cli.Dashboard.Panes;
using BuildPane.Cli.Doctor;
using BuildPane.Core.Abstractions;
using BuildPane.Core.Models;
using BuildPane.Runner.Provisioning;
using Spectre.Console;

namespace BuildPane.Cli.Composition;

public sealed class CommandOutput(IAnsiConsole console, TextWriter? error = null, TextReader? input = null, bool? inputRedirected = null, bool? outputRedirected = null)
{
    internal IAnsiConsole Console => console;
    internal TextWriter Writer => console.Profile.Out.Writer;
    internal TextWriter Error => error ?? System.Console.Error;
    internal TextReader Input => input ?? System.Console.In;
    internal bool InputRedirected => inputRedirected ?? System.Console.IsInputRedirected;
    internal bool OutputRedirected => outputRedirected ?? System.Console.IsOutputRedirected;

    /// <summary>Whether questions are off, whatever the terminal can do.</summary>
    internal bool NoInput { get; set; }

    /// <summary>
    /// Standard output then carries the command's document and nothing else, and standard error one JSON object per line.
    /// </summary>
    internal bool JsonMode { get; set; }

    internal void Line(string text)
    {
        if (JsonMode) { WriteError(new JsonObject { ["info"] = PaneContent.Clean(text) }.ToJsonString()); return; }
        try { console.WriteLine(PaneContent.Clean(text)); }
        catch (IOException) { }
    }

    /// <summary>A line of a log, which must not be wrapped.</summary>
    internal void Raw(string text)
    {
        try { Writer.WriteLine(PaneContent.Clean(text)); }
        catch (IOException) { }
    }

    internal void ErrorLine(string text) => WriteError(JsonMode ? new JsonObject { ["warning"] = PaneContent.Clean(text) }.ToJsonString() : PaneContent.Clean(text));

    /// <summary>The reason for a nonzero exit code.</summary>
    /// <param name="code">One of <see cref="ErrorCodes"/>.</param>
    internal void Failure(string code, string message) => WriteError(JsonMode ? FailureJson(code, message) : PaneContent.Clean(message));

    internal static string FailureJson(string code, string message) =>
        new JsonObject { ["error"] = new JsonObject { ["code"] = code, ["message"] = PaneContent.Clean(message) } }.ToJsonString();

    private void WriteError(string text)
    {
        try { Error.WriteLine(text); }
        catch (IOException) { }
    }

    internal void Json<T>(T value) => Writer.WriteLine(JsonSerializer.Serialize(value, typeof(T), CliJsonContext.Default));

    internal void HistoryJson(IReadOnlyList<JobExecution> jobs, bool steps = false) => Json(JsonOutput.History(jobs, steps));

    internal void StatusJson(StatusOutput status) => Json(JsonOutput.Status(status));

    internal void Table(string[] headers, IEnumerable<string?[]> rows)
    {
        var table = new Table().Border(TableBorder.Simple);
        foreach (string header in headers) table.AddColumn(header);
        foreach (string?[] row in rows) table.AddRow(row.Select(value => Markup.Escape(PaneContent.Clean(value ?? ""))).ToArray());
        console.Write(table);
    }
}

/// <summary>The documents behind <c>--json</c>, which the MCP server returns as well.</summary>
internal static class JsonOutput
{
    /// <param name="steps">Whether they were asked for. A job without the property has none on record.</param>
    internal static JsonArray History(IReadOnlyList<JobExecution> jobs, bool steps = false)
    {
        JsonArray json = JsonSerializer.SerializeToNode(jobs, CliJsonContext.Default.IReadOnlyListJobExecution)!.AsArray();
        for (int index = 0; index < json.Count; index++)
            if (!steps || jobs[index].Steps.Count == 0) json[index]?.AsObject().Remove("steps");
        return json;
    }

    internal static JsonObject Status(StatusOutput status)
    {
        JsonObject json = JsonSerializer.SerializeToNode(status, CliJsonContext.Default.StatusOutput)!.AsObject();
        if (json["snapshot"]?["recentRuns"] is JsonArray recent)
            foreach (JsonNode? job in recent) job?.AsObject().Remove("steps");
        return json;
    }

    /// <param name="settings">Null when the configuration could not be read.</param>
    internal static JsonObject Statistics(RunHistorySummary summary, BuildPaneSettings? settings)
    {
        JsonObject json = JsonSerializer.SerializeToNode(summary, CliJsonContext.Default.RunHistorySummary)!.AsObject();
        json["minuteMultipliers"] = settings is null ? null : JsonSerializer.SerializeToNode(settings.MinuteMultipliers, CliJsonContext.Default.MinuteMultipliers);
        json["minutePrices"] = settings is null ? null : JsonSerializer.SerializeToNode(settings.MinutePrices.Effective(), CliJsonContext.Default.MinutePrices);
        return json;
    }
}

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, UseStringEnumConverter = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(StatusOutput))]
[JsonSerializable(typeof(StartupStatus))]
[JsonSerializable(typeof(IReadOnlyList<RunnerProfile>))]
[JsonSerializable(typeof(IReadOnlyList<DoctorResult>))]
[JsonSerializable(typeof(IReadOnlyList<JobExecution>))]
[JsonSerializable(typeof(JobLogLine))]
[JsonSerializable(typeof(RunHistorySummary))]
[JsonSerializable(typeof(MinuteMultipliers))]
[JsonSerializable(typeof(MinutePrices))]
[JsonSerializable(typeof(JsonObject))]
[JsonSerializable(typeof(JsonArray))]
[JsonSerializable(typeof(CommandMessage))]
[JsonSerializable(typeof(CleanResult))]
[JsonSerializable(typeof(IReadOnlyList<BuildOutput>))]
[JsonSerializable(typeof(IReadOnlyList<DiscoveredOutput>))]
[JsonSerializable(typeof(AddOutput))]
[JsonSerializable(typeof(RunnerActionOutput))]
[JsonSerializable(typeof(RunnerActionsOutput))]
[JsonSerializable(typeof(RerunOutput))]
[JsonSerializable(typeof(VersionOutput))]
[JsonSerializable(typeof(IReadOnlyList<WorkflowOutput>))]
[JsonSerializable(typeof(StartedWorkflowOutput))]
internal sealed partial class CliJsonContext : JsonSerializerContext;

internal sealed record StatusOutput(bool DaemonRunning, IReadOnlyList<RunnerProfile> ConfiguredRunners, DashboardSnapshot? Snapshot, long? WorkBytes);
internal sealed record CommandMessage(string Message);

/// <param name="Status">Stable for scripts, unlike <paramref name="Message"/>.</param>
internal sealed record RunnerActionOutput(string Runner, string Status, string? Message = null, string? Version = null);

internal sealed record RerunOutput(long RunId, string Status);

internal sealed record AddOutput(IReadOnlyList<AddedRunner> Added, IReadOnlyList<FailedRunner> Failed);

/// <param name="RunsOn">Every label a workflow can use for this runner.</param>
/// <param name="Problem">The runner works, but its job hooks do not.</param>
internal sealed record AddedRunner(string Id, string Name, RunnerScope Scope, string Target, string Version, IReadOnlyList<string> RunsOn, string? RunnerGroup, string? Problem)
{
    public static AddedRunner From(ProvisioningResult result) => new(result.Profile.Id, result.Profile.Name, result.Profile.Scope, result.Profile.Target, result.RunnerVersion,
        RunnerLabels.Effective(result.Profile.Labels), result.Profile.RunnerGroup, result.Hooks.Message);
}

/// <param name="Name">Null when none of the target's runners got as far as a name.</param>
internal sealed record FailedRunner(string? Name, string Target, string Code, string Message);
