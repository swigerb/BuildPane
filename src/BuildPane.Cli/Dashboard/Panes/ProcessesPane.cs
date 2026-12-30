using System.Globalization;
using BuildPane.Core.Models;
using Spectre.Console;
using Spectre.Console.Rendering;

namespace BuildPane.Cli.Dashboard.Panes;

internal static class ProcessesPane
{
    public static IRenderable Render(ProcessesViewState view, int height, int width, DateTimeOffset now)
    {
        int contentWidth = Math.Max(0, width - (height >= 3 && width >= 3 ? 2 : 0));
        int available = Math.Max(1, height - (height >= 3 ? 2 : 1));
        // The question comes first, so that it is visible whenever the pane is.
        var lines = new List<PaneLine> { Heading(view, contentWidth) };
        if (view.Items is { Count: > 0 } items)
        {
            int rows = Math.Max(0, available - lines.Count);
            int selected = view.SelectedIndex;
            int start = Math.Max(0, Math.Min(selected - rows / 2, items.Count - rows));
            for (int index = start; index < Math.Min(items.Count, start + rows); index++) lines.Add(Row(items[index], index == selected, contentWidth, now));
        }
        else if (view.Error is null) lines.Add(PaneLine.Text(view.Items is null ? " Reading processes..." : " The job is not running any process right now.", Color.Grey));
        return new PaneContent(view.Title, lines, height);
    }

    private static PaneLine Heading(ProcessesViewState view, int width)
    {
        if (view.Confirming is { } process)
        {
            string question = $" [Y] Yes  [N] No  End {process.Name} ({Id(process)}){(view.Machine is { } machine ? " on " + machine : "")} and everything below it?";
            return PaneLine.Text(PaneContent.Shorten(question, width), Color.Yellow, true);
        }
        if (view.Error is { } error) return PaneLine.Text(PaneContent.Shorten(" " + error, width), Color.Yellow);
        return new(new Fragment(" ↑/↓ select  K end  Esc back", Color.Grey), new Fragment(width >= 60 ? "CPU     MEMORY   TIME " : "", Color.Grey, Right: true));
    }

    private static PaneLine Row(JobProcess process, bool selected, int width, DateTimeOffset now)
    {
        string running = process.StartedAt is { } started ? Display.Duration(now - started) : "--";
        string usage = $" {Display.Percent(process.CpuPercent),4} {Display.Bytes(process.MemoryBytes),10}" + (width >= 45 ? $" {running,8} " : " ");
        string indent = new(' ', Math.Min(process.Depth, 8) * 2);
        string id = $"{indent}{Id(process)} ";
        int room = Math.Max(0, width - PaneContent.Cells(id) - PaneContent.Cells(usage) - 2);
        string name = PaneContent.Shorten(process.Name, room);
        string command = room - PaneContent.Cells(name) is var left and > 6 && process.CommandLine is { } line ? "  " + PaneContent.Shorten(line, left - 2) : "";
        return new(new Fragment(selected ? ">" : " ", Color.Cyan1, true), new Fragment(id, Color.Grey), new Fragment(name, Color.White, selected),
            new Fragment(command, Color.Grey), new Fragment(usage, process.CpuPercent >= 50 ? Color.Yellow : Color.White, Right: true));
    }

    private static string Id(JobProcess process) => process.Reference.Id.ToString(CultureInfo.InvariantCulture);
}
