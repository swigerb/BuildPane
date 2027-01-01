using System.Text;
using System.Text.RegularExpressions;
using BuildPane.Core.Abstractions;
using BuildPane.Core.Models;
using BuildPane.Core.Redaction;

namespace BuildPane.Runner.Supervision;

internal sealed class JobLogCapture
{
    private const int MaxFailureLines = 18;
    private const int MaxStrongFailures = 4;
    private const int MaxWeakFailures = 2;
    private const int MaxFailureSelection = 20;
    // Even 40 long lines and their separators fit within the excerpt's byte limit.
    private const int MaxLineBytes = 400;
    private readonly List<Entry> normal = [];
    private readonly List<Entry> important = [];
    private readonly List<Entry> recent = [];
    private readonly List<FailureBlock> strongFailures = [];
    private readonly List<FailureBlock> weakFailures = [];
    private FailureBlock? activeFailure;
    private Entry? firstError;
    private Entry[] errorContext = [];
    // A job's masks must survive eviction from the shared redactor until its last late save.
    private readonly SecretRedactor masks = new(int.MaxValue);
    private readonly PrivateKeyLines key = new();
    private int index;
    private static readonly Regex Escapes = new(@"\x1b\[[0-?]*[ -/]*[@-~]|\x1b\][^\x07\x1b]*(?:\x07|\x1b\\)|\x1b[ -/]*[0-~]", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex TestResult = new(@"^\s*(?:\[\s*(?<status>PASS|FAIL|SKIP)(?:ED)?\s*\]\s*|(?<status>Passed|Failed|Skipped|PASS|FAIL|SKIP)\s+)(?<name>\S.*)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex ResultDuration = new(@"(?:\[\s*\d+(?:[.,]\d+)?\s*(?:ms|s|sec|seconds?|min|minutes?)\s*\]|\(\s*\d+(?:[.,]\d+)?\s*(?:ms|s|sec|seconds?|min|minutes?)\s*\))\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex ErrorMessage = new(@"^\s*Error Message\s*:", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    internal JobExecution? Job { get; set; }
    internal Task? PendingSave { get; set; }

    /// <summary>Without colors and other control characters.</summary>
    internal static string Clean(string line) => line.Any(c => char.IsControl(c) && c != '\t') ? new(Escapes.Replace(line, "").Where(c => !char.IsControl(c) || c == '\t').ToArray()) : line;

    /// <returns>The masked lines.</returns>
    internal IReadOnlyList<string> Add(string text, LogSeverity severity, ISecretRedactor redactor)
    {
        List<string> lines = [];
        foreach (string raw in text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            string line = Clean(raw);
            if (line.Length == 0) continue;
            LogSeverity level = severity;
            line = redactor.Redact(masks.Redact(key.Mask(line)));
            lines.Add(line);
            int id = index++;
            bool explicitError = line.Contains("##[error]", StringComparison.OrdinalIgnoreCase);
            if (explicitError) level = LogSeverity.Error;
            else if (line.Contains("##[warning]", StringComparison.OrdinalIgnoreCase) && level != LogSeverity.Error) level = LogSeverity.Warning;
            string bounded = line.Length > 4096 ? line[..(char.IsHighSurrogate(line[4095]) ? 4095 : 4096)] : line;
            var entry = new Entry(id, level, bounded);
            TrackFailure(entry);
            var collection = level is LogSeverity.Error or LogSeverity.Warning ? important : normal;
            if (collection.Count > 0 && collection[^1].Text == bounded) continue;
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
        return lines;
    }

    private void TrackFailure(Entry entry)
    {
        Match result = TestResult.Match(entry.Text);
        if (result.Success && result.Groups["name"].Value[0] != ':')
        {
            activeFailure = null;
            if (result.Groups["status"].Value.StartsWith("fail", StringComparison.OrdinalIgnoreCase))
            {
                string name = result.Groups["name"].Value;
                if (firstError is not null || name.Equals("to", StringComparison.OrdinalIgnoreCase) || name.StartsWith("to ", StringComparison.OrdinalIgnoreCase)) return;
                bool strong = !name.StartsWith("executing ", StringComparison.OrdinalIgnoreCase) && ResultDuration.IsMatch(name);
                var block = new FailureBlock(strong) { AwaitingMessage = true };
                block.Lines.Add(entry);
                if (strong) KeepStrong(block);
                else Keep(weakFailures, block, MaxWeakFailures);
                activeFailure = block;
            }
            return;
        }
        if (activeFailure is null) return;
        bool errorMessage = ErrorMessage.IsMatch(entry.Text);
        if (errorMessage) activeFailure.HasErrorMessage = true;
        if (activeFailure.AwaitingMessage)
        {
            activeFailure.AwaitingMessage = false;
            if (!activeFailure.Strong && errorMessage)
            {
                activeFailure.Strong = true;
                weakFailures.Remove(activeFailure);
            }
        }
        if (activeFailure.Strong && errorMessage) KeepStrong(activeFailure);
        if (activeFailure.Lines.Count < MaxFailureLines) activeFailure.Lines.Add(entry);
        if (activeFailure.Lines.Count == MaxFailureLines) activeFailure = null;
    }

    private void KeepStrong(FailureBlock block)
    {
        if (strongFailures.Contains(block)) return;
        if (strongFailures.Count == MaxStrongFailures)
        {
            int eviction = strongFailures.FindIndex(candidate => !candidate.HasErrorMessage);
            if (eviction >= 0) strongFailures.RemoveAt(eviction);
            else if (block.HasErrorMessage) strongFailures.RemoveAt(0);
            else return;
        }
        strongFailures.Add(block);
    }

    private static void Keep(List<FailureBlock> blocks, FailureBlock block, int limit)
    {
        blocks.Add(block);
        if (blocks.Count > limit) blocks.RemoveAt(0);
    }

    internal string Excerpt(ISecretRedactor redactor)
    {
        Entry[] failures = FailureEntries(strongFailures.Count > 0 ? strongFailures : weakFailures);
        var all = normal.Concat(important).Concat(failures).Concat(errorContext).Concat(firstError is { } error ? [error] : [])
            .DistinctBy(line => line.Index).OrderBy(line => line.Index).ToArray();
        if (all.Length == 0) return "No job output was captured.";
        foreach (var line in all) redactor.Redact(line.Text);
        List<Entry> selected = [];
        if (firstError is { } anchor)
        {
            selected.Add(anchor);
            AddSelected(selected, failures.Where(line => line.Index < anchor.Index));
            AddSelected(selected, errorContext.AsEnumerable().Reverse());
            AddSelected(selected, important.AsEnumerable().Reverse().Where(line => line.Index < anchor.Index));
            AddSelected(selected, important.AsEnumerable().Reverse().Where(line => line.Index > anchor.Index && line.Severity == LogSeverity.Warning));
            AddSelected(selected, all.Reverse().Where(line => line.Index < anchor.Index));
        }
        else
        {
            AddSelected(selected, failures);
            AddSelected(selected, all.TakeLast(20));
            AddSelected(selected, important.AsEnumerable().Reverse());
            AddSelected(selected, all.Reverse());
        }
        List<(int Index, string Text)> lines = [];
        foreach (Entry line in selected)
        {
            string clean = redactor.Redact(masks.Redact(line.Text));
            if (clean.Length == 0) continue;
            lines.Add((line.Index, LimitLine(clean)));
        }
        return string.Join('\n', lines.OrderBy(line => line.Index).Select(line => line.Text));
    }

    private static Entry[] FailureEntries(List<FailureBlock> blocks)
    {
        var newest = blocks.AsEnumerable().Reverse().ToArray();
        // Give each failure its header and early diagnostics before filling any one block.
        return Enumerable.Range(0, MaxFailureLines)
            .SelectMany(offset => newest.Where(block => offset < block.Lines.Count).Select(block => block.Lines[offset]))
            .Take(MaxFailureSelection).ToArray();
    }

    private static string LimitLine(string line)
    {
        if (Encoding.UTF8.GetByteCount(line) <= MaxLineBytes) return line;
        int head = PrefixBytes(line, 300);
        int tail = 0;
        int end = line.Length;
        while (end > head)
        {
            int start = end - 1;
            if (char.IsLowSurrogate(line[start]) && start > head && char.IsHighSurrogate(line[start - 1])) start--;
            int bytes = Encoding.UTF8.GetByteCount(line.AsSpan(start, end - start));
            if (tail + bytes > MaxLineBytes - 300 - 3) break;
            tail += bytes;
            end = start;
        }
        return line[..head] + "..." + line[end..];
    }

    private static int PrefixBytes(string line, int maximum)
    {
        int position = 0, bytes = 0;
        while (position < line.Length)
        {
            int chars = char.IsHighSurrogate(line[position]) && position + 1 < line.Length && char.IsLowSurrogate(line[position + 1]) ? 2 : 1;
            int next = Encoding.UTF8.GetByteCount(line.AsSpan(position, chars));
            if (bytes + next > maximum) break;
            bytes += next;
            position += chars;
        }
        return position;
    }

    private static void AddSelected(List<Entry> selected, IEnumerable<Entry> lines)
    {
        foreach (var line in lines)
            if (selected.Count < JobExecution.MaxExcerptLines && !selected.Any(value => value.Index == line.Index)) selected.Add(line);
    }

    private sealed record Entry(int Index, LogSeverity Severity, string Text);

    private sealed class FailureBlock(bool strong)
    {
        internal bool Strong { get; set; } = strong;
        internal bool HasErrorMessage { get; set; }
        internal bool AwaitingMessage { get; set; }
        internal List<Entry> Lines { get; } = [];
    }
}
