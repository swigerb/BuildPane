using System.Text.RegularExpressions;
using BuildPane.Core.Abstractions;

namespace BuildPane.Core.Redaction;

public sealed class SecretRedactor : ISecretRedactor
{
    private const string QuotedOrBare = """(?:"(?:\\.|[^"\\\r\n])*"|'(?:\\.|[^'\\\r\n])*'|[^\s,;]+)""";
    private static readonly Regex Patterns = new(
        @"(?<url>\b[A-Za-z][A-Za-z0-9+.-]*://)[^/\s@?#]+@|"
        + @"(?<authorization>\bauthorization[""']?[ \t]*[:=][ \t]*)(?:(?<scheme>Bearer|Basic|token|Digest|Negotiate|OAuth)[ \t]+)?(?<credential>" + QuotedOrBare + @")|"
        + @"(?<key>\b[A-Za-z0-9_]*(?:token|secret|password|passwd|(?:api|access|account|private|shared)[_-]?key|credential)[A-Za-z0-9_]*[""']?[ \t]*[:=][ \t]*)(?<value>" + QuotedOrBare + @")|"
        + @"(?<bearer>\bBearer[ \t]+)[A-Za-z0-9._~+/-]+=*|"
        + @"(?:gh[pousr]_[A-Za-z0-9_]{12,}|github_pat_[A-Za-z0-9_]{12,})\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex Mask = new(@"::add-mask::[ \t]*([^\r\n]*)", RegexOptions.CultureInvariant);
    private readonly object gate = new();
    private readonly int maxSecrets;
    private readonly HashSet<string> secretSet = new(StringComparer.Ordinal);
    private string[] secrets = [];

    /// <summary>Retains at most <paramref name="maxSecrets"/> distinct known values; overflow fails explicitly rather than unmasking earlier secrets.</summary>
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
            AddSecret(value);
        }
        text = Mask.Replace(text, "::add-mask::***");
        string[] known;
        lock (gate) known = secrets;
        foreach (string secret in known)
            text = text.Replace(secret, "***", StringComparison.Ordinal);
        return Patterns.Replace(text, match =>
        {
            if (match.Groups["url"].Success) return match.Groups["url"].Value + "***@";
            if (match.Groups["authorization"].Success)
                return match.Groups["authorization"].Value + (match.Groups["scheme"].Success ? match.Groups["scheme"].Value + " " : "") + MaskValue(match.Groups["credential"].Value);
            if (match.Groups["key"].Success)
                return match.Groups["key"].Value + MaskValue(match.Groups["value"].Value);
            if (match.Groups["bearer"].Success) return match.Groups["bearer"].Value + "***";
            return "***";
        });
    }

    public void AddSecret(string secret)
    {
        if (string.IsNullOrWhiteSpace(secret)) return;
        string[] values = new[] { secret }.Concat(secret.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
            .Where(value => value.Length >= 4 && value != "***").Distinct(StringComparer.Ordinal).ToArray();
        lock (gate)
        {
            string[] missing = values.Where(value => !secretSet.Contains(value)).ToArray();
            if (missing.Length == 0) return;
            if (missing.Length > maxSecrets - secretSet.Count)
                throw new InvalidOperationException($"The redactor cannot register more than {maxSecrets} secrets; existing secrets were retained.");
            string[] updated = secrets;
            foreach (string value in missing)
            {
                int low = 0, high = updated.Length;
                while (low < high)
                {
                    int middle = low + (high - low) / 2;
                    int comparison = Compare(updated[middle], value);
                    if (comparison < 0) low = middle + 1;
                    else high = middle;
                }
                string[] next = new string[updated.Length + 1];
                Array.Copy(updated, next, low);
                next[low] = value;
                Array.Copy(updated, low, next, low + 1, updated.Length - low);
                updated = next;
                secretSet.Add(value);
            }
            secrets = updated;
        }
    }

    private static string MaskValue(string value)
    {
        return value.Length >= 2 && (value[0] == '"' && value[^1] == '"' || value[0] == '\'' && value[^1] == '\'')
            ? value[0] + "***" + value[^1] : "***";
    }

    private static int Compare(string left, string right)
    {
        int length = right.Length.CompareTo(left.Length);
        return length != 0 ? length : StringComparer.Ordinal.Compare(left, right);
    }
}
