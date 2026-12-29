using BuildPane.Core.Models;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace BuildPane.Runner.Builds;

/// <summary>Reads the manual trigger of a workflow file. The API has no other way to learn about it.</summary>
internal static class WorkflowFile
{
    private const int MaxDepth = 100;

    /// <returns>The inputs, or null when the workflow has no manual trigger or cannot be read.</returns>
    internal static IReadOnlyList<WorkflowInput>? ManualInputs(string text)
    {
        try
        {
            if (TooDeep(text)) return null;
            var stream = new YamlStream();
            stream.Load(new StringReader(text));
            if (stream.Documents.Count == 0 || stream.Documents[0].RootNode is not YamlMappingNode root) return null;
            YamlNode? dispatch;
            switch (Child(root, "on"))
            {
                case YamlScalarNode { Value: "workflow_dispatch" }: return [];
                case YamlSequenceNode events: return events.Children.Any(item => item is YamlScalarNode { Value: "workflow_dispatch" }) ? [] : null;
                case YamlMappingNode events when events.Children.ContainsKey(new YamlScalarNode("workflow_dispatch")): dispatch = Child(events, "workflow_dispatch"); break;
                default: return null;
            }
            return dispatch is YamlMappingNode options && Child(options, "inputs") is YamlMappingNode inputs
                ? [.. inputs.Children.Where(item => item.Key is YamlScalarNode { Value.Length: > 0 }).Select(item => Input(((YamlScalarNode)item.Key).Value!, item.Value as YamlMappingNode))] : [];
        }
        catch (Exception error) when (error is YamlException or ArgumentException or InvalidOperationException) { return null; }
    }

    private static WorkflowInput Input(string name, YamlMappingNode? options)
    {
        WorkflowInputType type = Text(options, "type") switch
        {
            "boolean" => WorkflowInputType.Boolean,
            "choice" => WorkflowInputType.Choice,
            "number" => WorkflowInputType.Number,
            "environment" => WorkflowInputType.Environment,
            _ => WorkflowInputType.Text,
        };
        string? value = Text(options, "default");
        return new(name, type)
        {
            Description = Text(options, "description"), Required = bool.TryParse(Text(options, "required"), out bool required) && required,
            Default = type == WorkflowInputType.Boolean ? value?.ToLowerInvariant() : value,
            Options = type == WorkflowInputType.Choice && options is not null && Child(options, "options") is YamlSequenceNode list
                ? [.. list.Children.OfType<YamlScalarNode>().Select(item => item.Value ?? "")] : [],
        };
    }

    private static YamlNode? Child(YamlMappingNode node, string name) => node.Children.TryGetValue(new YamlScalarNode(name), out YamlNode? value) ? value : null;

    private static string? Text(YamlMappingNode? node, string name) =>
        node is not null && Child(node, name) is YamlScalarNode { Value: { } value } scalar && !(scalar.Style == ScalarStyle.Plain && value is "" or "~" or "null") ? value : null;

    /// <summary>The tree is built by recursion, and a stack overflow would end the process.</summary>
    private static bool TooDeep(string text)
    {
        var parser = new Parser(new StringReader(text));
        int depth = 0;
        while (parser.MoveNext())
        {
            depth += parser.Current!.NestingIncrease;
            if (depth > MaxDepth) return true;
        }
        return false;
    }
}
