using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using BuildPane.Cli.Dashboard.Panes;
using BuildPane.Core.Abstractions;
using ModelContextProtocol.Protocol;

namespace BuildPane.Cli.Mcp;

/// <summary>Turns a JSON document into a tool result: redacted, free of control characters and limited in size.</summary>
internal static class McpContent
{
    /// <summary>Roughly 12,000 to 16,000 tokens, which assistants accept in one result.</summary>
    internal const int MaxBytes = 48 * 1024;

    internal const int MaxText = 4000;
    private const string Omitted = "…";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <param name="newestLast">Drop entries from the start of the list instead of the end.</param>
    /// <param name="keepEnd">Keep the end of long texts instead of the start.</param>
    /// <param name="minText">Shorten texts down to this length before dropping entries.</param>
    /// <param name="dropFirst">Name of the nested lists to shorten before any other list.</param>
    internal static CallToolResult Create(ISecretRedactor redactor, JsonNode document, bool newestLast = false, bool keepEnd = false, int maxText = MaxText, int? minText = null, string? dropFirst = null)
    {
        bool shortened = false;
        List<JsonList> lists = [];
        // Redact whole texts before cutting them, so that a cut cannot hide part of a secret from the patterns.
        Edit(document, text => Clean(redactor, text));
        Edit(document, Limit);
        while (Size(document) > MaxBytes && maxText / 2 >= (minText ?? maxText))
        {
            maxText /= 2;
            Edit(document, Limit);
        }
        FindLists(document, "");
        while (Size(document) > MaxBytes)
        {
            JsonList? largest = lists.Where(list => list.Items.Count > 0).OrderByDescending(list => dropFirst is not null && list.Name == dropFirst).ThenByDescending(list => list.Items.Count).FirstOrDefault();
            if (largest is null) break;
            for (int count = Math.Max(1, largest.Items.Count / 16); count > 0; count--)
                largest.Items.RemoveAt(newestLast ? 0 : largest.Items.Count - 1);
        }
        List<string> notes = [.. lists.Where(list => list.Items.Count < list.Total && Attached(list.Items, document))
            .Select(list => $"{(list.Name.Length == 0 ? "The list" : list.Name)} is cut to the {(newestLast ? "last" : "first")} {list.Items.Count} of {list.Total} entries.")];
        if (shortened) notes.Add($"Long texts are cut to {maxText} characters, marked with {Omitted}.");
        var result = new CallToolResult { Content = [new TextContentBlock { Text = document.ToJsonString(Json) }] };
        if (notes.Count > 0) result.Content.Add(new TextContentBlock { Text = string.Join(' ', notes) });
        return result;

        void FindLists(JsonNode? node, string name)
        {
            if (node is JsonObject properties)
                foreach (var (key, value) in properties) FindLists(value, name.Length == 0 ? key : name + "." + key);
            else if (node is JsonArray items)
            {
                lists.Add(new(name, items, items.Count));
                foreach (JsonNode? item in items) FindLists(item, name);
            }
        }

        string Limit(string text)
        {
            if (text.Length <= maxText) return text;
            shortened = true;
            if (keepEnd)
            {
                int start = text.Length - maxText + 1;
                return Omitted + text[(char.IsLowSurrogate(text[start]) ? start + 1 : start)..];
            }
            int end = maxText - 1;
            return text[..(char.IsHighSurrogate(text[end - 1]) ? end - 1 : end)] + Omitted;
        }
    }

    internal static CallToolResult Message(ISecretRedactor redactor, string text, bool error = false) =>
        new() { Content = [new TextContentBlock { Text = Clean(redactor, text) }], IsError = error };

    private static string Clean(ISecretRedactor redactor, string text) =>
        redactor.Redact(string.Join('\n', text.ReplaceLineEndings("\n").Split('\n').Select(PaneContent.Clean)));

    private static void Edit(JsonNode? node, Func<string, string> edit)
    {
        if (node is JsonObject properties)
        {
            foreach (var (key, value) in properties.ToArray())
            {
                if (Text(value) is { } text) properties[key] = edit(text);
                else Edit(value, edit);
            }
        }
        else if (node is JsonArray items)
        {
            for (int index = 0; index < items.Count; index++)
            {
                if (Text(items[index]) is { } text) items[index] = edit(text);
                else Edit(items[index], edit);
            }
        }
    }

    private static string? Text(JsonNode? node) =>
        node is JsonValue value && value.GetValueKind() == JsonValueKind.String ? value.GetValue<string>() : null;

    private static int Size(JsonNode document) => Encoding.UTF8.GetByteCount(document.ToJsonString(Json));

    /// <summary>A nested list disappears along with the entry that contained it.</summary>
    private static bool Attached(JsonNode node, JsonNode document)
    {
        while (node.Parent is { } parent) node = parent;
        return ReferenceEquals(node, document);
    }

    private sealed record JsonList(string Name, JsonArray Items, int Total);
}
