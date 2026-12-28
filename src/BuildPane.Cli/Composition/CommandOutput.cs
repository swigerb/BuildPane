using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using BuildPane.Cli.Commands;
using BuildPane.Cli.Dashboard.Panes;
using BuildPane.Cli.Doctor;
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

    internal void Line(string text)
    {
        try { console.WriteLine(PaneContent.Clean(text)); }
        catch (IOException) { }
    }

    internal void ErrorLine(string text)
    {
        try { Error.WriteLine(PaneContent.Clean(text)); }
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

    /// <param name="multipliers">Null when the configuration could not be read.</param>
    internal static JsonObject Statistics(RunHistorySummary summary, MinuteMultipliers? multipliers)
    {
        JsonObject json = JsonSerializer.SerializeToNode(summary, CliJsonContext.Default.RunHistorySummary)!.AsObject();
        json["minuteMultipliers"] = multipliers is null ? null : JsonSerializer.SerializeToNode(multipliers, CliJsonContext.Default.MinuteMultipliers);
        return json;
    }
}

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, UseStringEnumConverter = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(StatusOutput))]
[JsonSerializable(typeof(StartupStatus))]
[JsonSerializable(typeof(IReadOnlyList<RunnerProfile>))]
[JsonSerializable(typeof(IReadOnlyList<DoctorResult>))]
[JsonSerializable(typeof(IReadOnlyList<JobExecution>))]
[JsonSerializable(typeof(RunHistorySummary))]
[JsonSerializable(typeof(MinuteMultipliers))]
[JsonSerializable(typeof(JsonObject))]
[JsonSerializable(typeof(JsonArray))]
[JsonSerializable(typeof(CommandMessage))]
[JsonSerializable(typeof(CleanResult))]
[JsonSerializable(typeof(IReadOnlyList<BuildOutput>))]
[JsonSerializable(typeof(IReadOnlyList<DiscoveredOutput>))]
internal sealed partial class CliJsonContext : JsonSerializerContext;

internal sealed record StatusOutput(bool DaemonRunning, IReadOnlyList<RunnerProfile> ConfiguredRunners, DashboardSnapshot? Snapshot, long? WorkBytes);
internal sealed record CommandMessage(string Message);
