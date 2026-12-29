using System.Buffers;
using System.Text.RegularExpressions;
using BuildPane.Core.Abstractions;

namespace BuildPane.Core.Redaction;

public sealed class SecretRedactor : ISecretRedactor
{
    // JSON can hold a quote as \u0022, which leaves no word boundary in front of what follows.
    private const string Start = @"(?:\\u[0-9A-Fa-f]{4}|\\[nrt]|\b)";
    private const string Quote = """(?:\\?["']|\\+u002[27])?""";
    private const string QuotedOrBare = """(?:\\+u0022|\\"(?:\\{3}"|\\[^"\r\n]|[^\\\r\n])*(?:\\"|\r?$|\z)|"(?:\\.|[^"\\\r\n])*(?:"|\r?$|\z)|'(?:\\.|[^'\\\r\n])*(?:'|\r?$|\z)|[^\s,;]""";
    private static readonly Regex Patterns = Build("+)");

    /// <summary>The same with only the first character of a value without quotes, for looking inside of one.</summary>
    private static readonly Regex Names = Build(")");

    private static Regex Build(string bareLength) => new(
        @"(?<url>\b[A-Za-z][A-Za-z0-9+.-]*://)[^/\s?#]+@|"
        + @"(?<authorization>" + Start + "authorization" + Quote + @"[ \t]*[:=][ \t]*)(?:(?<scheme>Bearer|Basic|token|Digest|Negotiate|OAuth)[ \t]+)?(?<credential>" + QuotedOrBare + bareLength + @")|"
        + @"(?<key>\b[A-Za-z0-9_]*(?:token|secret|password|passwd|(?:api|access|account|private|shared)[_-]?key|credential)[A-Za-z0-9_]*" + Quote + @"[ \t]*[:=][ \t]*)(?<value>" + QuotedOrBare + bareLength + @")|"
        + @"(?<option>--(?:token|secret|password|passwd|(?:api|access|account|private|shared)[_-]?key|credential)[ \t]+)(?<optionValue>" + QuotedOrBare + bareLength + @")|"
        + @"(?<bearer>" + Start + @"Bearer[ \t]+)(?:[A-Za-z0-9._~+/-]|" + Escaped + ")+=*|"
        + @"(?:gh[pousr]_[A-Za-z0-9._-]{12,}|github_pat_[A-Za-z0-9_]{12,}\b)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking | RegexOptions.Multiline);
    // Formats that are recognized without a name in front. The case matters: it keeps ordinary words out.
    // JSON can hold a line end as \n, and a plus, slash or equals sign as \u002B and the like, also escaped twice.
    private const string Break = @"(?:\s|\\+[rn])";
    private const string Escaped = @"\\+u00(?:2[BbFf]|3[Dd])|\\+/";
    private const string EndOfKey = @"-----END [A-Z ]{0,20}PRIVATE KEY(?: BLOCK)?-----";
    private static readonly Regex Formats = new(
        @"(?<keep>" + Start + @"sig=)(?:[A-Za-z0-9%+/=_-]|" + Escaped + "){20,}|"
        + @"(?<keep>\bhooks\.slack\.com/(?:services|workflows|triggers)/)[A-Za-z0-9/_-]{20,}|"
        + @"(?<keep>\\[nrt]|\\u[0-9A-Fa-f]{4}|\b)(?:(?:AKIA|ASIA)[A-Z0-9]{16}\b"
        + @"|npm_[A-Za-z0-9]{36}\b"
        + @"|oy2[a-z0-9]{43}\b"
        + @"|xox[a-z]-[A-Za-z0-9-]{10,}|xapp-[A-Za-z0-9-]{10,}"
        + @"|sk-ant-[A-Za-z0-9_-]{20,}|sk-(?:proj|svcacct|admin|or-v1)-[A-Za-z0-9_-]{20,}|sk-[A-Za-z0-9]{48,}"
        + @"|AIza[A-Za-z0-9_-]{35}|ya29\.[A-Za-z0-9_-]{20,}|GOCSPX-[A-Za-z0-9_-]{20,}"
        + @"|[rs]k_(?:live|test)_[A-Za-z0-9]{16,}|whsec_[A-Za-z0-9+/=]{24,}"
        + @"|glpat-[A-Za-z0-9_.-]{20,}|pypi-[A-Za-z0-9_-]{50,}|hf_[A-Za-z0-9]{34}\b"
        + @"|eyJ[A-Za-z0-9_-]{8,}\.eyJ[A-Za-z0-9_-]{8,}\.[A-Za-z0-9_-]*)|"
        // Up to the end of the key, or without one, whatever looks like a key.
        + @"-----BEGIN [A-Z ]{0,20}PRIVATE KEY(?: BLOCK)?-----(?:[\s\S]*?" + EndOfKey + "|"
        + Break + @"*(?:[A-Z][A-Za-z-]+: [^\r\n\\]*" + Break + "+)*(?:" + Break + "*(?:[A-Za-z0-9+/=]|" + Escaped + "){16,})*)",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking | RegexOptions.ExplicitCapture);

    /// <summary>One of these is in every match of <see cref="Formats"/>. Looking for them first keeps ordinary lines fast.</summary>
    private static readonly SearchValues<string> FormatHints = SearchValues.Create(["sig=", "hooks.slack.com/", "AKIA", "ASIA", "npm_", "oy2", "xox", "xapp-", "sk-", "AIza", "ya29.",
        "GOCSPX-", "k_live_", "k_test_", "whsec_", "glpat-", "pypi-", "hf_", "eyJ", "-----BEGIN "], StringComparison.Ordinal);
    private static readonly Regex Mask = new(@"::add-mask::[ \t]*([^\r\n]*)", RegexOptions.CultureInvariant);
    private static readonly Regex CommaAssignment = new(@",[A-Za-z0-9_.-]+[ \t]*[:=]", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private readonly object gate = new();
    private readonly int maxSecrets;
    private readonly SecretSet registered = new();
    private readonly SecretSet jobMasks = new();
    private string[]? secrets;

    /// <summary>Retains at most <paramref name="maxSecrets"/> distinct values in each of the registered and job-mask sets; the oldest value is evicted.</summary>
    public SecretRedactor(int maxSecrets = 4096)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxSecrets);
        this.maxSecrets = maxSecrets;
    }

    public string Redact(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        foreach (Match mask in Mask.Matches(text))
        {
            string value = mask.Groups[1].Value.Trim();
            value = value.Replace("%0D", "\r", StringComparison.OrdinalIgnoreCase)
                .Replace("%0A", "\n", StringComparison.OrdinalIgnoreCase)
                .Replace("%25", "%", StringComparison.OrdinalIgnoreCase);
            Add(value, jobMasks);
        }
        text = Mask.Replace(text, "::add-mask::***");
        string[] known;
        lock (gate)
        {
            if (secrets is null)
            {
                secrets = registered.Values.Concat(jobMasks.Values).Distinct(StringComparer.Ordinal).ToArray();
                Array.Sort(secrets, Compare);
            }
            known = secrets;
        }
        foreach (string secret in known)
            text = text.Replace(secret, "***", StringComparison.Ordinal);
        if (text.AsSpan().ContainsAny(FormatHints)) text = Formats.Replace(text, match => match.Groups["keep"].Value + "***");
        var result = new System.Text.StringBuilder(text.Length);
        int position = 0;
        Match match = Patterns.Match(text);
        while (match.Success)
        {
            result.Append(text, position, match.Index - position).Append(Replacement(match));
            (int start, int end) = Span(text, match, 0);
            // A value without quotes can hold the name of the next secret, as in "Bearer token: x", so that one goes as well.
            match = Names.Match(text, start);
            while (match.Success && match.Index < end)
            {
                (start, end) = Span(text, match, end);
                match = Names.Match(text, start);
            }
            if (match.Success) match = Patterns.Match(text, match.Index);
            position = end;
        }
        return result.Append(text, position, text.Length - position).ToString();
    }

    /// <summary>Where to look for the next match, and where what is masked so far ends, which is not before <paramref name="end"/>.</summary>
    private static (int Start, int End) Span(string text, Match match, int end)
    {
        int matched = match.Index + match.Length;
        if (match.Groups["bearer"] is { Success: true } bearer) return (bearer.Index + bearer.Length, Math.Max(end, matched));
        if (Value(match) is not { } value) return (matched, Math.Max(end, matched));
        int escaped = EscapedQuoteLength(text.AsSpan(value.Index));
        bool quoted = escaped > 0 || value.ValueSpan[0] is '"' or '\'' || value.ValueSpan.StartsWith("\\\"", StringComparison.Ordinal);
        int start = escaped > 0 ? value.Index + escaped : quoted ? matched : match.Groups["scheme"] is { Success: true } scheme ? scheme.Index : value.Index;
        if (!quoted)
        {
            // Not reading what is masked already again keeps long lines fast.
            matched = Math.Max(value.Index, end);
            while (matched < text.Length && text[matched] is not (',' or ';') && !char.IsWhiteSpace(text[matched])) matched++;
        }
        else matched = start;
        return (start, matched <= end ? end : SkipCommaContinuations(text, matched));
    }

    private static readonly string[] ValueGroups = ["value", "optionValue", "credential"];

    private static Group? Value(Match match) =>
        ValueGroups.Select(name => match.Groups[name]).FirstOrDefault(group => group.Success);

    /// <summary>
    /// The length of a value at the start of the text, between quotes that are written as \u0022. Up to the end of the line
    /// if it isn't clear where the value ends. 0 for other values.
    /// </summary>
    private static int EscapedQuoteLength(ReadOnlySpan<char> text)
    {
        const string Quote = "u0022";
        int opening = text.IndexOfAnyExcept('\\');
        if (opening < 1 || !text[opening..].StartsWith(Quote, StringComparison.OrdinalIgnoreCase)) return 0;
        bool unclear = false;
        int position = opening + Quote.Length;
        while (text[position..].IndexOfAny('\\', '\r', '\n') is var next and >= 0)
        {
            position += next;
            if (text[position] != '\\') return position;
            int slashes = text[position..].IndexOfAnyExcept('\\');
            if (slashes < 0) break;
            position += slashes;
            if (!text[position..].StartsWith(Quote, StringComparison.OrdinalIgnoreCase)) continue;
            position += Quote.Length;
            // More of them in front stand for a quote in the value, or for backslashes at its end, which come in fours.
            if (slashes < opening || (slashes - opening) % (4 * opening) != 0) unclear = true;
            else if (!unclear) return position;
        }
        return text.Length;
    }

    private static int SkipCommaContinuations(string text, int position)
    {
        while (position + 1 < text.Length && text[position] == ',')
        {
            int end = position + 1;
            while (end < text.Length && text[end] is not (',' or ';') && !char.IsWhiteSpace(text[end])) end++;
            if (end == position + 1 || CommaAssignment.IsMatch(text[position..end])) break;
            position = end;
        }
        return position;
    }

    private static string Replacement(Match match)
    {
        {
            if (match.Groups["url"].Success) return match.Groups["url"].Value + "***@";
            if (match.Groups["authorization"].Success)
                return match.Groups["authorization"].Value + (match.Groups["scheme"].Success ? match.Groups["scheme"].Value + " " : "") + MaskValue(match.Groups["credential"].Value);
            if (match.Groups["key"].Success)
                return match.Groups["key"].Value + MaskValue(match.Groups["value"].Value);
            if (match.Groups["option"].Success)
                return match.Groups["option"].Value + MaskValue(match.Groups["optionValue"].Value);
            if (match.Groups["bearer"].Success) return match.Groups["bearer"].Value + "***";
            return "***";
        }
    }

    public void AddSecret(string secret) => Add(secret, registered);

    private void Add(string secret, SecretSet target)
    {
        if (string.IsNullOrWhiteSpace(secret)) return;
        string[] values = new[] { secret }.Concat(secret.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
            .Where(value => value.Length >= 4 && value != "***").Distinct(StringComparer.Ordinal).ToArray();
        lock (gate)
        {
            foreach (string value in values)
            {
                if (ReferenceEquals(target, registered)) jobMasks.Remove(value);
                else if (registered.Contains(value)) continue;
                if (target.Add(value, maxSecrets)) secrets = null;
            }
        }
    }

    private static string MaskValue(string value)
    {
        if (value.Length > 1 && value[0] == '\\' && value.EndsWith("u0022", StringComparison.OrdinalIgnoreCase)) return @"\u0022***\u0022";
        if (value.EndsWith('\r')) return MaskValue(value[..^1]) + "\r";
        if (value.StartsWith("\\\"", StringComparison.Ordinal))
            return value.Length >= 4 && value.EndsWith("\\\"", StringComparison.Ordinal) ? "\\\"***\\\"" : "\\\"***";
        if (value.Length > 0 && value[0] is '"' or '\'')
            return value.Length >= 2 && value[^1] == value[0] ? value[0] + "***" + value[^1] : value[0] + "***";
        var assignment = CommaAssignment.Match(value);
        return assignment.Success ? "***" + value[assignment.Index..] : "***";
    }

    private static int Compare(string left, string right)
    {
        int length = right.Length.CompareTo(left.Length);
        return length != 0 ? length : StringComparer.Ordinal.Compare(left, right);
    }

    private sealed class SecretSet
    {
        private readonly LinkedList<string> order = new();
        private readonly Dictionary<string, LinkedListNode<string>> values = new(StringComparer.Ordinal);

        internal IEnumerable<string> Values => order;

        internal bool Contains(string value) => values.ContainsKey(value);

        internal bool Add(string value, int maximum)
        {
            if (values.ContainsKey(value)) return false;
            if (order.Count == maximum) Remove(order.First!.Value);
            values.Add(value, order.AddLast(value));
            return true;
        }

        internal void Remove(string value)
        {
            if (values.Remove(value, out var node)) order.Remove(node!);
        }
    }
}
