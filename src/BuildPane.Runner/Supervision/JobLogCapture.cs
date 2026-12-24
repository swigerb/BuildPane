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
    // A job's masks must survive eviction from the shared redactor until its last late save.
    private readonly SecretRedactor masks = new(int.MaxValue);
    private int index;
    private static readonly Regex Escapes = new(@"\x1b\[[0-?]*[ -/]*[@-~]|\x1b\][^\x07\x1b]*(?:\x07|\x1b\\)|\x1b[ -/]*[0-~]", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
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
            if (line.Contains("##[error]", StringComparison.OrdinalIgnoreCase)) level = LogSeverity.Error;
            else if (line.Contains("##[warning]", StringComparison.OrdinalIgnoreCase) && level != LogSeverity.Error) level = LogSeverity.Warning;
            string bounded = line.Length > 4096 ? line[..4096] : line;
            var collection = level is LogSeverity.Error or LogSeverity.Warning ? important : normal;
            if (collection.Count > 0 && collection[^1].Text == bounded) continue;
            collection.Add((id, level, bounded));
            if (collection.Count > 200) collection.RemoveAt(0);
        }
    }

    internal string Excerpt(ISecretRedactor redactor)
    {
        var all = normal.Concat(important).OrderBy(line => line.Index).ToArray();
        if (all.Length == 0) return "No job output was captured.";
        foreach (var line in all) redactor.Redact(line.Text);
        var selected = all.TakeLast(20).ToList();
        foreach (var line in important.AsEnumerable().Reverse())
            if (selected.Count < JobExecution.MaxExcerptLines && !selected.Any(value => value.Index == line.Index)) selected.Add(line);
        foreach (var line in all.Reverse())
            if (selected.Count < JobExecution.MaxExcerptLines && !selected.Any(value => value.Index == line.Index)) selected.Add(line);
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
}
