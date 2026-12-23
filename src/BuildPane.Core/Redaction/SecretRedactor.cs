using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using BuildPane.Core.Abstractions;

namespace BuildPane.Core.Redaction;

public sealed class SecretRedactor : ISecretRedactor
{
    private static readonly Regex Patterns = new(
        @"(?i)\b(?:gh[pousr]_[A-Za-z0-9_]{12,}|github_pat_[A-Za-z0-9_]{12,})\b|\bBearer[ \t]+[A-Za-z0-9._~+/-]+=*|\b(?:[A-Za-z0-9_]*(?:token|secret|password|passwd|api[_-]?key|authorization|credential)[A-Za-z0-9_]*)[ \t]*[:=][ \t]*(?:""[^""\r\n]*""|'[^'\r\n]*'|[^\s,;]+)",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex Mask = new(@"::add-mask::[ \t]*(.+)", RegexOptions.CultureInvariant);
    private readonly object gate = new();
    private string[] secrets = [];

    public string Redact(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var mask = Mask.Match(text);
        if (mask.Success)
            AddSecret(mask.Groups[1].Value.Trim());
        string[] known;
        lock (gate) known = secrets;
        foreach (string secret in known)
            text = text.Replace(secret, "***", StringComparison.Ordinal);
        text = Patterns.Replace(text, match =>
        {
            string value = match.Value;
            if (value.StartsWith("Bearer", StringComparison.OrdinalIgnoreCase))
                return value[..6] + " ***";
            int split = value.IndexOfAny([':', '=']);
            return split >= 0 ? value[..(split + 1)] + " ***" : "***";
        });
        return text;
    }

    public void AddSecret(string secret)
    {
        if (string.IsNullOrWhiteSpace(secret) || secret.Length < 4 || secret == "***") return;
        lock (gate)
        {
            if (!secrets.Contains(secret, StringComparer.Ordinal))
                secrets = [.. secrets.Append(secret).OrderByDescending(value => value.Length).ThenBy(value => value, StringComparer.Ordinal)];
        }
    }
}
