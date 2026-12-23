using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Spectre.Console;
using Spectre.Console.Rendering;

namespace BuildPane.Cli.Dashboard.Panes;

internal readonly record struct Fragment(string Text, Color? Color = null, bool Bold = false);

internal sealed record PaneLine(params Fragment[] Parts)
{
    public static PaneLine Text(string text, Color? color = null, bool bold = false) =>
        new(new Fragment(text, color, bold));
}

internal sealed class PaneContent(string title, IReadOnlyList<PaneLine> lines, int height, bool border = true, bool joinLeft = false) : IRenderable
{
    private static readonly Regex Ansi = new(
        @"(?:(?:\x1B\[|\x9B)[0-?]*[ -/]*[@-~]|(?:\x1B\]|\x9D)[^\x07\x1B\x9C]*(?:\x07|\x1B\\|\x9C)|\x1B[@-_])",
        RegexOptions.CultureInvariant);

    public Measurement Measure(RenderOptions options, int maxWidth) => new(1, maxWidth);

    public IEnumerable<Segment> Render(RenderOptions options, int maxWidth)
    {
        int width = Math.Max(0, maxWidth);
        if (width == 0 || height == 0)
        {
            yield break;
        }

        bool drawBorder = border && width >= 3 && height >= 4;
        if (drawBorder)
        {
            yield return new Segment((joinLeft ? "" : "+") + new string('-', joinLeft ? width - 1 : width - 2) + "+");
            yield return Segment.LineBreak;
            yield return new Segment(joinLeft ? " " : "|");
            foreach (Segment part in Line(PaneLine.Text(title, Color.Cyan1, true), width - 2, options))
            {
                yield return part;
            }
            yield return new Segment("|");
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
        int rows = height - (drawBorder ? 3 : title.Length > 0 ? 1 : 0);
        for (int row = 0; row < rows; row++)
        {
            if (drawBorder)
            {
                yield return new Segment(joinLeft ? " " : "|");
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
                yield return new Segment("|");
            }
            yield return Segment.LineBreak;
        }

        if (drawBorder)
        {
            yield return new Segment((joinLeft ? "" : "+") + new string('-', joinLeft ? width - 1 : width - 2) + "+");
            yield return Segment.LineBreak;
        }
    }

    private static IEnumerable<Segment> Line(PaneLine line, int width, RenderOptions options)
    {
        int used = 0;
        int total = line.Parts.Sum(fragment => new Segment(Clean(fragment.Text)).CellCount());
        int budget = total > width ? width - 1 : width;
        foreach (Fragment fragment in line.Parts)
        {
            if (used >= budget)
            {
                break;
            }

            string safe = Clean(fragment.Text);
            if (safe.Length == 0)
            {
                continue;
            }

            var builder = new StringBuilder();
            TextElementEnumerator elements = StringInfo.GetTextElementEnumerator(safe);
            while (elements.MoveNext())
            {
                string element = elements.GetTextElement();
                int cells = new Segment(element).CellCount();
                if (cells > budget - used)
                {
                    break;
                }
                builder.Append(element);
                used += cells;
            }

            if (builder.Length > 0)
            {
                Style style = new(fragment.Color, decoration: fragment.Bold ? Decoration.Bold : Decoration.None);
                foreach (Segment segment in ((IRenderable)new Markup(Markup.Escape(builder.ToString()), style)).Render(options, width))
                {
                    if (!segment.IsLineBreak)
                    {
                        yield return segment;
                    }
                }
            }
        }

        if (total > width && width > 0)
        {
            yield return new Segment("~");
            used++;
        }
        if (used < width)
        {
            yield return new Segment(new string(' ', width - used));
        }
    }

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
            if (!char.IsControl(character) && character != '\uFFFD')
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
}
