using System.Globalization;
using BuildPane.Core.Abstractions;
using Spectre.Console;
using Spectre.Console.Rendering;

namespace BuildPane.Cli.Dashboard.Panes;

internal static class JobLogPane
{
    public static IRenderable Render(JobLogViewState view, int height, int width)
    {
        int contentWidth = Math.Max(0, width - (height >= 3 && width >= 3 ? 2 : 0));
        int available = Math.Max(1, height - (height >= 3 ? 2 : 1));
        List<PaneLine> lines = [Heading(view, contentWidth)];
        view.Rows = Math.Max(1, available - 1);
        view.Move(0);
        if (view.Lines is { } log)
            for (int index = view.Top; index < Math.Min(log.Count, view.Top + view.Rows); index++) lines.Add(Row(log[index], index == view.Found, view));
        return new PaneContent($"Log of {view.Job?.JobName}", lines, height);
    }

    private static PaneLine Heading(JobLogViewState view, int width)
    {
        if (view.Input is { } input) return PaneLine.Text(PaneContent.Shorten($" Search: {input}_", width), Color.Yellow, true);
        string position = view.Lines is { Count: > 0 } log
            ? string.Create(CultureInfo.InvariantCulture, $"{view.Top + 1}-{Math.Min(log.Count, view.Top + view.Rows)}/{log.Count} ") : "";
        string text = view.Message ?? (view.Search is null ? "/ search  ↑/↓ PgUp/PgDn Home/End  ←/→  Esc back" : $"'{view.Search}': n next  N previous  Esc clear");
        return new(new Fragment(PaneContent.Shorten(" " + text, Math.Max(0, width - position.Length - 1)), view.Message is null ? Color.Grey : Color.Yellow), new Fragment(position, Color.Grey, Right: true));
    }

    private static PaneLine Row(JobLogLine line, bool found, JobLogViewState view)
    {
        string text = PaneContent.Clean(line.Text);
        int start = Math.Min(view.Column, text.Length);
        if (start > 0 && start < text.Length && char.IsLowSurrogate(text[start])) start++;
        Color color = line.Time is null ? Color.Yellow
            : text.Contains("##[error]", StringComparison.OrdinalIgnoreCase) ? Color.Red
            : text.Contains("##[warning]", StringComparison.OrdinalIgnoreCase) ? Color.Yellow
            : view.Search is { } search && line.Matches(search) ? Color.Cyan1 : Color.White;
        return new(new Fragment(found ? ">" : " ", Color.Cyan1, true),
            new Fragment(line.Time is { } time ? time.ToLocalTime().ToString("HH:mm:ss ", CultureInfo.InvariantCulture) : "", Color.Grey), new Fragment(text[start..], color, found));
    }
}
