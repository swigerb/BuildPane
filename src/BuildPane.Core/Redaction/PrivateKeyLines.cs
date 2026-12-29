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
    private const string Begin = "-----BEGIN ", End = "-----END ", Name = "PRIVATE KEY-----";
    private int left;
    private int other;

    public string Mask(string line)
    {
        ArgumentNullException.ThrowIfNull(line);
        int begin = Marker(line, Begin, 0);
        if (begin >= 0)
        {
            left = Marker(line, End, begin) >= 0 ? 0 : MaxLines;
            other = 0;
            // The redactor masks the header, and a key that is on one line.
            return line;
        }
        if (left == 0) return line;
        left--;
        int end = Marker(line, End, 0);
        if (end >= 0)
        {
            left = 0;
            return "***" + line[(line.IndexOf(Name, end, StringComparison.Ordinal) + Name.Length)..];
        }
        string text = line.Trim().TrimStart('+', '-', '>', '|', ' ');
        int space = text.LastIndexOf(' ');
        // Logs can put a time in front.
        if (space > 0 && char.IsAsciiDigit(text[0]) && text[space - 1] == 'Z') text = text[(space + 1)..];
        if (text.StartsWith("Proc-Type:", StringComparison.Ordinal) || text.StartsWith("DEK-Info:", StringComparison.Ordinal)) return line;
        if (text.Length > 0 && text.All(character => char.IsAsciiLetterOrDigit(character) || character is '+' or '/' or '='))
        {
            other = 0;
            return "***";
        }
        if (text.Length > 0 && ++other > MaxOther) left = 0;
        return line;
    }

    private static int Marker(string line, string marker, int start)
    {
        int at = line.IndexOf(marker, start, StringComparison.Ordinal);
        if (at < 0) return -1;
        int name = line.IndexOf(Name, at, StringComparison.Ordinal);
        return name >= 0 && name - at <= 40 ? at : -1;
    }
}
