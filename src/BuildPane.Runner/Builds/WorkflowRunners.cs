using System.Text.RegularExpressions;
using BuildPane.Core.Abstractions;

namespace BuildPane.Runner.Builds;

/// <summary>
/// Reads what a workflow file asks for in <c>runs-on</c>. It looks at lines instead of parsing YAML, which is enough to
/// tell whether a repository is worth a look. Reusable workflows of other repositories are not followed.
/// </summary>
internal static partial class WorkflowRunners
{
    internal static (SelfHostedUse Use, IReadOnlyList<string> Labels) Read(string workflow)
    {
        string[] lines = Lines(workflow);
        List<string> values = [];
        for (int index = 0; index < lines.Length; index++)
        {
            Match match = RunsOn().Match(lines[index]);
            if (!match.Success) continue;
            int indent = match.Groups["indent"].Length;
            string value = match.Groups["value"].Value;
            // The rest of a flow value, a list or a mapping.
            while (index + 1 < lines.Length && (Open(value) || Indent(lines[index + 1]) > indent || match.Groups["value"].Length == 0 && Indent(lines[index + 1]) == indent && lines[index + 1].AsSpan(indent).StartsWith("- ", StringComparison.Ordinal)))
                value += "\n" + lines[++index].Trim();
            values.Add(value);
        }

        HashSet<string> labels = new(StringComparer.OrdinalIgnoreCase);
        bool group = false, decided = false;
        foreach (string value in values)
        {
            // A matrix lists its values in the same file, unless it is computed.
            decided |= Expression().Matches(value).Any(match => !match.Value.Contains("matrix.", StringComparison.OrdinalIgnoreCase));
            foreach (string item in Expression().Replace(value, "\0").Split(['\n', ',', '[', ']', '{', '}'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            {
                string text = item.StartsWith("- ", StringComparison.Ordinal) ? item[2..].Trim() : item;
                if (Key(text, "group") is not null) { group = true; continue; }
                text = (Key(text, "labels") ?? text).Trim(' ', '\'', '"');
                if (text.StartsWith("- ", StringComparison.Ordinal)) text = text[2..].Trim(' ', '\'', '"');
                if (text.Contains('\0'))
                {
                    // Part of a name is no label, and "ubuntu-${{ matrix.version }}" or "${{ matrix.os }}-latest" is GitHub's.
                    decided |= text != "\0" && !HostedPart().IsMatch(text);
                    continue;
                }
                if (text.Length is > 0 and <= 256 && text != "-" && !GitHubHosted(text)) labels.Add(text);
            }
        }
        // The word can also be in the expression itself or in the matrix.
        bool matrix = values.Any(value => value.Contains("matrix.", StringComparison.OrdinalIgnoreCase));
        bool named = values.Any(value => SelfHosted().IsMatch(value)) || matrix && SelfHosted().IsMatch(Matrix(lines));
        decided |= matrix && Matrix(lines).Contains("fromJSON", StringComparison.OrdinalIgnoreCase);
        SelfHostedUse use = named || labels.Count > 0 ? SelfHostedUse.Yes : group || decided ? SelfHostedUse.Possible : SelfHostedUse.No;
        return (use, [.. labels.Order(StringComparer.OrdinalIgnoreCase)]);
    }

    /// <summary>The names of GitHub's own runners start with the system and a version.</summary>
    internal static bool GitHubHosted(string label) => Hosted().IsMatch(label);

    /// <summary>Without comments, empty lines and the text of block scalars, such as scripts under <c>run</c>.</summary>
    private static string[] Lines(string workflow)
    {
        List<string> lines = [];
        int? block = null;
        foreach (string raw in workflow.ReplaceLineEndings("\n").Split('\n'))
        {
            string line = Comment().Replace(raw, "").TrimEnd();
            if (line.Length == 0) continue;
            if (block is { } outer)
            {
                if (Indent(line) > outer) continue;
                block = null;
            }
            // "- run: |" belongs to the key, which is further in than the dash.
            if (Block().Match(line) is { Success: true } start) block = start.Groups["indent"].Length;
            lines.Add(line);
        }
        return [.. lines];
    }

    /// <summary>The matrix of every job.</summary>
    private static string Matrix(string[] lines)
    {
        List<string> found = [];
        int? outer = null;
        foreach (string line in lines)
        {
            if (outer is { } indent && Indent(line) <= indent) outer = null;
            if (outer is null && !MatrixKey().IsMatch(line)) continue;
            outer ??= Indent(line);
            found.Add(line);
        }
        return string.Join('\n', found);
    }

    private static bool Open(string value) => value.Count(character => character is '[' or '{') > value.Count(character => character is ']' or '}');
    private static int Indent(string line) => line.Length - line.TrimStart(' ').Length;
    private static string? Key(string text, string name) => text.StartsWith(name + ":", StringComparison.Ordinal) ? text[(name.Length + 1)..] : null;

    [GeneratedRegex("""^(?<indent>\s*(-\s+)?)["']?runs-on["']?\s*:\s*(?<value>.*)$""")]
    private static partial Regex RunsOn();
    [GeneratedRegex(@"^(?<indent>\s*(-\s+)?)[^\s#][^:]*:\s+[|>][+\-0-9]*$")]
    private static partial Regex Block();
    [GeneratedRegex(@"(^|\s)#.*$")]
    private static partial Regex Comment();
    [GeneratedRegex(@"\$\{\{.*?\}\}", RegexOptions.Singleline)]
    private static partial Regex Expression();
    [GeneratedRegex(@"(?<![\w-])self-hosted(?![\w-])", RegexOptions.IgnoreCase)]
    private static partial Regex SelfHosted();
    [GeneratedRegex("""(^|[{,])\s*["']?matrix["']?\s*:""")]
    private static partial Regex MatrixKey();
    [GeneratedRegex(@"^(ubuntu|windows|macos)-|-latest$", RegexOptions.IgnoreCase)]
    private static partial Regex HostedPart();
    [GeneratedRegex(@"^(ubuntu|windows|macos)-(latest|slim|\d)", RegexOptions.IgnoreCase)]
    private static partial Regex Hosted();
}
