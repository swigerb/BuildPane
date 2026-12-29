using System.Text.RegularExpressions;

namespace BuildPane.Core.Redaction;

/// <summary>
/// Masks the lines of a private key that arrives one line at a time. Each of them alone looks like any other text, so
/// this remembers the header. Use one instance per stream of lines, before redacting. Not thread-safe.
/// </summary>
public sealed class PrivateKeyLines
{
    // Covers an RSA key of 16384 bits. Other output can come in between.
    private const int MaxLines = 250;
    private const int MaxOther = 5;
    private static readonly Regex Begin = new("-----BEGIN [A-Z ]{0,20}PRIVATE KEY(?: BLOCK)?-----", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex End = new("-----END [A-Z ]{0,20}PRIVATE KEY(?: BLOCK)?-----", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    // The last line of a key can be short. The others are long enough to be told apart from what tools put around them.
    private static readonly Regex Body = new("[A-Za-z0-9+/=]{40,}", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly char[] Around = [' ', '\t', '+', '-', '>', '#', '"', '\'', '\\', ',', ';'];
    private int left;
    private int other;
    private bool afterFullLine;

    public string Mask(string line)
    {
        ArgumentNullException.ThrowIfNull(line);
        if (line.Contains("-----BEGIN ", StringComparison.Ordinal) && Begin.Match(line) is { Success: true } begin)
        {
            left = End.IsMatch(line, begin.Index) ? 0 : MaxLines;
            other = 0;
            afterFullLine = false;
            // The redactor masks the header, and a key that is on one line.
            return line;
        }
        if (left == 0) return line;
        left--;
        if (End.Match(line) is { Success: true } end)
        {
            left = 0;
            return Body.Replace(line[..end.Index], "***") + "***" + line[(end.Index + end.Length)..];
        }
        string masked = Body.Replace(line, "***");
        bool last = afterFullLine;
        afterFullLine = masked != line;
        if (afterFullLine) { other = 0; return masked; }
        string text = line.Trim(Around);
        foreach (string escape in new[] { "\\n", "\\r" })
            if (text.EndsWith(escape, StringComparison.Ordinal)) text = text[..^2];
        // Line numbers, times and names of containers stand in front.
        text = text[(text.LastIndexOfAny([' ', '\t', '|', ':']) + 1)..].Trim(Around);
        if (text.Length > 0 && (line.AsSpan().Trim().Length == text.Length || last || text.EndsWith('=') || text.StartsWith('=')) && text.All(character => char.IsAsciiLetterOrDigit(character) || character is '+' or '/' or '='))
        {
            other = 0;
            return line.Replace(text, "***", StringComparison.Ordinal);
        }
        // Headers such as DEK-Info belong to the key.
        if (line.AsSpan().Trim().Length > 0 && ++other > MaxOther) left = 0;
        return line;
    }
}
