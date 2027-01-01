using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Spectre.Console;
using Spectre.Console.Rendering;

namespace BuildPane.Cli.Dashboard.Panes;

internal readonly record struct Fragment(string Text, Color? Color = null, bool Bold = false, bool Right = false, string? Link = null);

internal sealed record PaneLine(params Fragment[] Parts)
{
    public static PaneLine Text(string text, Color? color = null, bool bold = false) =>
        new(new Fragment(text, color, bold));
}

internal sealed class PaneContent(string title, IReadOnlyList<PaneLine> lines, int height, bool border = true,
    bool joinLeft = false, bool joinRight = false, PaneLine? titleLine = null) : IRenderable
{
    private static readonly Regex Ansi = new(
        @"(?:(?:\x1B\[|\x9B)[0-?]*[ -/]*[@-~]|(?:\x1B\]|\x9D)[^\x07\x1B\x9C\x9D]*(?:\x07|\x1B\\|\x9C)|\x1B[@-_])",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    public Measurement Measure(RenderOptions options, int maxWidth) => new(1, maxWidth);

    public IEnumerable<Segment> Render(RenderOptions options, int maxWidth)
    {
        int width = Math.Max(0, maxWidth);
        if (width == 0 || height == 0)
        {
            yield break;
        }

        bool drawBorder = border && width >= 3 && height >= 3;
        if (drawBorder)
        {
            char horizontal = options.Unicode ? '─' : '-';
            char topLeft = options.Unicode ? '╭' : '+';
            char topRight = options.Unicode ? (joinRight ? '┬' : '╮') : '+';
            if (!joinLeft)
            {
                yield return new Segment(topLeft.ToString(), new Style(Color.Grey));
            }
            else
            {
                yield return new Segment(horizontal.ToString(), new Style(Color.Grey));
            }
            int titleWidth = width - 2;
            if (titleWidth > 0)
            {
                PaneLine heading = titleLine ?? PaneLine.Text(title, Color.Cyan1, true);
                int titleCells = heading.Parts.Sum(part => new Segment(Glyphs(Clean(part.Text), options.Unicode)).CellCount());
                if (titleCells > 0 && titleCells + 2 <= titleWidth)
                {
                    if (!joinLeft)
                    {
                        yield return new Segment(horizontal.ToString(), new Style(Color.Grey));
                    }
                    foreach (Segment part in Line(heading, titleCells, options))
                    {
                        yield return part;
                    }
                    yield return new Segment(new string(horizontal, titleWidth - titleCells - (joinLeft ? 0 : 1)), new Style(Color.Grey));
                }
                else if (titleCells > 0 && titleWidth > 2)
                {
                    foreach (Segment part in Line(heading, titleWidth, options))
                    {
                        yield return part;
                    }
                }
                else
                {
                    yield return new Segment(new string(horizontal, titleWidth), new Style(Color.Grey));
                }
            }
            yield return new Segment(topRight.ToString(), new Style(Color.Grey));
            yield return Segment.LineBreak;
        }
        else if (title.Length > 0)
        {
            foreach (Segment part in Line(PaneLine.Text(title, Color.Cyan1, true), width, options))
            {
                yield return part;
            }
            yield return Segment.LineBreak;
        }

        int contentWidth = drawBorder ? width - 2 : width;
        int rows = height - (drawBorder ? 2 : title.Length > 0 ? 1 : 0);
        for (int row = 0; row < rows; row++)
        {
            if (drawBorder)
            {
                yield return new Segment(joinLeft ? " " : options.Unicode ? "│" : "|", new Style(Color.Grey));
            }
            if (row < lines.Count)
            {
                foreach (Segment part in Line(lines[row], contentWidth, options))
                {
                    yield return part;
                }
            }
            else
            {
                yield return new Segment(new string(' ', contentWidth));
            }
            if (drawBorder)
            {
                yield return new Segment(options.Unicode ? "│" : "|", new Style(Color.Grey));
            }
            yield return Segment.LineBreak;
        }

        if (drawBorder)
        {
            char horizontal = options.Unicode ? '─' : '-';
            char bottomLeft = options.Unicode ? '╰' : '+';
            char bottomRight = options.Unicode ? (joinRight ? '┴' : '╯') : '+';
            yield return new Segment((joinLeft ? horizontal : bottomLeft) + new string(horizontal, width - 2) + bottomRight, new Style(Color.Grey));
            yield return Segment.LineBreak;
        }
    }

    private static IEnumerable<Segment> Line(PaneLine line, int width, RenderOptions options)
    {
        int used = 0;
        int total = line.Parts.Sum(fragment => new Segment(Glyphs(Clean(fragment.Text), options.Unicode)).CellCount());
        int remainingRight = line.Parts.Where(fragment => fragment.Right).Sum(fragment => new Segment(Glyphs(Clean(fragment.Text), options.Unicode)).CellCount());
        bool overflow = total > width;
        foreach (Fragment fragment in line.Parts)
        {
            string safe = Glyphs(Clean(fragment.Text), options.Unicode);
            int cells = new Segment(safe).CellCount();
            if (fragment.Right)
            {
                int padding = width - used - remainingRight;
                if (padding > 0)
                {
                    if (overflow && padding > 0)
                    {
                        yield return new Segment("~");
                        if (padding > 1)
                        {
                            yield return new Segment(new string(' ', padding - 1));
                        }
                        overflow = false;
                    }
                    else
                    {
                        yield return new Segment(new string(' ', padding));
                    }
                    used += padding;
                }
                remainingRight -= cells;
            }
            if (safe.Length == 0)
            {
                continue;
            }

            var builder = new StringBuilder();
            TextElementEnumerator elements = StringInfo.GetTextElementEnumerator(safe);
            int budget = fragment.Right ? width - (overflow && cells > width - used ? 1 : 0) : Math.Max(0, width - remainingRight - (overflow ? 1 : 0));
            while (elements.MoveNext())
            {
                string element = elements.GetTextElement();
                int elementCells = new Segment(element).CellCount();
                if (elementCells > budget - used)
                {
                    break;
                }
                builder.Append(element);
                used += elementCells;
            }

            if (builder.Length > 0)
            {
                Style style = new(fragment.Color, decoration: fragment.Bold ? Decoration.Bold : Decoration.None);
                if (fragment.Link is { } link && options.Ansi && options.Capabilities is IReadOnlyAnsiCapabilities { Links: true })
                {
                    yield return new Segment(builder.ToString(), style, new Link(link));
                }
                else
                {
                    foreach (Segment segment in ((IRenderable)new Markup(Markup.Escape(builder.ToString()), style)).Render(options, width))
                    {
                        if (!segment.IsLineBreak)
                        {
                            yield return segment;
                        }
                    }
                }
            }
        }

        if (overflow && remainingRight == 0 && width - used >= 1)
        {
            yield return new Segment("~");
            used++;
        }
        if (used < width)
        {
            yield return new Segment(new string(' ', width - used));
        }
    }

    private static string Glyphs(string text, bool unicode) => unicode ? text : text
        .Replace('●', '*').Replace('○', 'o').Replace('⚙', '*').Replace('↻', '>').Replace('✖', 'x').Replace('✓', '+')
        .Replace('×', 'x').Replace('·', '-').Replace('‖', '|').Replace('█', '#').Replace('░', '.')
        .Replace('↑', '^').Replace('↓', 'v').Replace('←', '<').Replace('→', '>').Replace('…', '~')
        .Replace('⠋', '|').Replace('⠙', '/').Replace('⠹', '-').Replace('⠸', '\\')
        .Replace('⠼', '|').Replace('⠴', '/').Replace('⠦', '-').Replace('⠧', '\\')
        .Replace('⠇', '|').Replace('⠏', '/');

    public static string Clean(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        string value = Ansi.Replace(text, string.Empty);
        var builder = new StringBuilder(value.Length);
        foreach (char character in value)
        {
            if (!char.IsControl(character) && character != '\uFFFD' && character is not (>= '\u202A' and <= '\u202E') and not (>= '\u2066' and <= '\u2069'))
            {
                builder.Append(character);
            }
            else if (character is '\t')
            {
                builder.Append(' ');
            }
        }
        return builder.ToString();
    }

    internal static int Cells(string text) => new Segment(Clean(text)).CellCount();

    internal static string Shorten(string text, int width)
    {
        text = Clean(text);
        if (width <= 0) return "";
        if (Cells(text) <= width) return text;
        if (width == 1) return "…";
        var builder = new StringBuilder();
        int used = 0;
        TextElementEnumerator elements = StringInfo.GetTextElementEnumerator(text);
        while (elements.MoveNext())
        {
            string element = elements.GetTextElement();
            int cells = Cells(element);
            if (used + cells > width - 1) break;
            builder.Append(element);
            used += cells;
        }
        return builder.Append('…').ToString();
    }
}
