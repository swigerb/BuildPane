using System.Text;
using System.Text.RegularExpressions;
using BuildPane.Core.Abstractions;
using BuildPane.Core.Models;
using BuildPane.Core.Redaction;

namespace BuildPane.Runner.Supervision;

internal sealed class JobLogCapture
{
    private readonly List<(int Index, LogSeverity Severity, string Text)> normal = [];
    private readonly List<(int Index, LogSeverity Severity, string Text)> important = [];
    private readonly List<(int Index, LogSeverity Severity, string Text)> recent = [];
    private readonly List<(int Index, LogSeverity Severity, string Text)> testFailure = [];
    private (int Index, LogSeverity Severity, string Text)? firstError;
    private (int Index, LogSeverity Severity, string Text)[] errorContext = [];
    // A job's masks must survive eviction from the shared redactor until its last late save.
    private readonly SecretRedactor masks = new(int.MaxValue);
    private int index;
    private static readonly Regex Escapes = new(@"\x1b\[[0-?]*[ -/]*[@-~]|\x1b\][^\x07\x1b]*(?:\x07|\x1b\\)|\x1b[ -/]*[0-~]", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex TestFailure = new(@"^\s*(?:\[\s*FAIL\s*\]\s*|(?:Failed|FAIL)\s+)(?<name>\S.*)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    internal JobExecution? Job { get; set; }
    internal Task? PendingSave { get; set; }

    internal void Add(string text, LogSeverity severity, ISecretRedactor redactor)
    {
        foreach (string raw in text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            string line = new(Escapes.Replace(raw, "").Where(c => !char.IsControl(c) || c == '\t').ToArray());
            if (line.Length == 0) continue;
            LogSeverity level = severity;
            line = redactor.Redact(masks.Redact(line));
            int id = index++;
            bool explicitError = line.Contains("##[error]", StringComparison.OrdinalIgnoreCase);
            if (explicitError) level = LogSeverity.Error;
            else if (line.Contains("##[warning]", StringComparison.OrdinalIgnoreCase) && level != LogSeverity.Error) level = LogSeverity.Warning;
            string bounded = line.Length > 4096 ? line[..4096] : line;
            var collection = level is LogSeverity.Error or LogSeverity.Warning ? important : normal;
            if (collection.Count > 0 && collection[^1].Text == bounded) continue;
            var entry = (id, level, bounded);
            Match failure = TestFailure.Match(bounded);
            bool testFailed = failure.Success && !failure.Groups["name"].Value.Equals("to", StringComparison.OrdinalIgnoreCase) &&
                !failure.Groups["name"].Value.StartsWith("to ", StringComparison.OrdinalIgnoreCase) && failure.Groups["name"].Value[0] != ':';
            if (testFailed && testFailure.Count == 0)
            {
                testFailure.Add(entry);
            }
            else if (testFailure.Count is > 0 and < 18) testFailure.Add(entry);
            if (explicitError && firstError is null)
            {
                firstError = entry;
                errorContext = [.. recent];
            }
            collection.Add(entry);
            if (collection.Count > 200) collection.RemoveAt(0);
            recent.Add(entry);
            if (recent.Count > 20) recent.RemoveAt(0);
        }
    }

    internal string Excerpt(ISecretRedactor redactor)
    {
        var all = normal.Concat(important).Concat(testFailure).Concat(errorContext).Concat(firstError is { } error ? [error] : [])
            .DistinctBy(line => line.Index).OrderBy(line => line.Index).ToArray();
        if (all.Length == 0) return "No job output was captured.";
        foreach (var line in all) redactor.Redact(line.Text);
        List<(int Index, LogSeverity Severity, string Text)> selected = [];
        if (firstError is { } anchor)
        {
            selected.Add(anchor);
            AddSelected(selected, testFailure.Where(line => line.Index < anchor.Index));
            AddSelected(selected, errorContext.AsEnumerable().Reverse());
            AddSelected(selected, important.AsEnumerable().Reverse().Where(line => line.Index < anchor.Index));
            AddSelected(selected, important.AsEnumerable().Reverse().Where(line => line.Index > anchor.Index && line.Severity == LogSeverity.Warning));
            AddSelected(selected, all.Reverse().Where(line => line.Index < anchor.Index));
        }
        else
        {
            AddSelected(selected, all.TakeLast(20));
            AddSelected(selected, testFailure);
            AddSelected(selected, important.AsEnumerable().Reverse());
            AddSelected(selected, all.Reverse());
        }
        List<string> lines = [];
        int bytes = 0;
        foreach (var line in selected.OrderByDescending(line => line.Index))
        {
            string clean = redactor.Redact(masks.Redact(line.Text));
            if (clean.Length == 0) continue;
            int available = JobExecution.MaxExcerptBytes - bytes - (lines.Count == 0 ? 0 : 1);
            if (available <= 0) break;
            int length = 0, count = 0;
            while (length < clean.Length)
            {
                int chars = char.IsHighSurrogate(clean[length]) && length + 1 < clean.Length && char.IsLowSurrogate(clean[length + 1]) ? 2 : 1;
                int next = Encoding.UTF8.GetByteCount(clean.AsSpan(length, chars));
                if (count + next > available) break;
                count += next;
                length += chars;
            }
            if (length == 0) break;
            lines.Add(clean[..length]);
            bytes += count + (lines.Count == 1 ? 0 : 1);
        }
        lines.Reverse();
        return string.Join('\n', lines);
    }

    private static void AddSelected(List<(int Index, LogSeverity Severity, string Text)> selected, IEnumerable<(int Index, LogSeverity Severity, string Text)> lines)
    {
        foreach (var line in lines)
            if (selected.Count < JobExecution.MaxExcerptLines && !selected.Any(value => value.Index == line.Index)) selected.Add(line);
    }
}
