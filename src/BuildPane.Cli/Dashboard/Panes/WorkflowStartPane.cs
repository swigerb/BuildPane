using BuildPane.Core.Models;
using Spectre.Console;
using Spectre.Console.Rendering;

namespace BuildPane.Cli.Dashboard.Panes;

internal static class WorkflowStartPane
{
    public static IRenderable Render(WorkflowStartViewState view, int height, int width)
    {
        int contentWidth = Math.Max(0, width - (height >= 3 && width >= 3 ? 2 : 0));
        int available = Math.Max(1, height - (height >= 3 ? 2 : 1));
        int room = Math.Max(0, available - 1);
        // Comes first, because the question depends on what has been shown.
        List<PaneLine> summary = view.Step == StartStep.Confirm ? Summary(view, room, contentWidth) : [];
        List<PaneLine> lines = [Heading(view, contentWidth), .. summary];
        switch (view.Step)
        {
            case StartStep.Repository: List(lines, view, room, index => (view.Repositories[index].ToString(), "")); break;
            case StartStep.Workflow when view.Available is { } found: List(lines, view, room, index => (found.Workflows[index].Name, "  " + found.Workflows[index].File)); break;
            case StartStep.Form: Form(lines, view, room, contentWidth); break;
        }
        return new PaneContent(view.Step == StartStep.Repository ? "Start a workflow" : $"Start a workflow in {view.Repository}", lines, height);
    }

    private static PaneLine Heading(WorkflowStartViewState view, int width)
    {
        if (view.Step == StartStep.Confirm && !view.Busy)
            return PaneLine.Text(PaneContent.Shorten(view.Seen ? " Start this workflow?  [Y] Yes  [N/Esc] No" : view.NoRoom ? " Not enough room to show what would start. Enlarge the terminal, or Esc." : " Start this workflow? First read it all with ↓  [N/Esc] No", width), Color.Yellow, true);
        if (view.Message is { } message) return PaneLine.Text(PaneContent.Shorten(" " + message, width), Color.Yellow);
        string text = view.Input is not null ? "Type the value  Enter done  Esc undo" : view.Step switch
        {
            StartStep.Repository => "Choose a repository  Enter next  Esc close",
            StartStep.Workflow => view.Available is null ? "Asking GitHub for workflows...  Esc back" : "Choose a workflow  Enter next  Esc back",
            _ when view.Busy => $"Reading the workflow on {view.Branch}...",
            _ => "↑/↓ select  Enter edit  ←/→ change  Esc back",
        };
        return PaneLine.Text(PaneContent.Shorten(" " + text, width), Color.Grey);
    }

    private static void List(List<PaneLine> lines, WorkflowStartViewState view, int room, Func<int, (string Name, string More)> row)
    {
        int start = Start(view, room);
        for (int index = start; index < Math.Min(view.Rows, start + room); index++)
        {
            (string name, string more) = row(index);
            bool selected = index == view.Selected;
            lines.Add(new(new Fragment(selected ? "> " : "  ", Color.Cyan1, true), new Fragment(name, Color.White, selected), new Fragment(more, Color.Grey)));
        }
    }

    private static void Form(List<PaneLine> lines, WorkflowStartViewState view, int room, int width)
    {
        IReadOnlyList<WorkflowInput> inputs = view.Workflow!.Inputs;
        // The selected input explains itself below, if there is room.
        string? about = view.SelectedInput is { } chosen ? About(chosen) : null;
        int list = Math.Max(1, room - (about is not null && room >= 4 ? 1 : 0));
        int names = Math.Min(Math.Max(6, inputs.Count == 0 ? 0 : inputs.Max(input => PaneContent.Cells(input.Name) + 1)), Math.Max(6, width / 3));
        int start = Start(view, list);
        for (int index = start; index < Math.Min(view.Rows, start + list); index++)
        {
            bool selected = index == view.Selected;
            var marker = new Fragment(selected ? "> " : "  ", Color.Cyan1, true);
            if (index == view.Rows - 1) { lines.Add(new(marker, new Fragment($"Start {view.Workflow.Name}...", Color.Green, selected))); continue; }
            WorkflowInput? input = index == 0 ? null : inputs[index - 1];
            string name = PaneContent.Shorten(input is null ? "Branch" : input.Name + (input.Required ? "*" : ""), names);
            string value = selected && view.Input is { } typed ? Tail(typed, width - names - 6) + "_" : input is null ? view.Branch : view.Value(input);
            bool choose = selected && view.Input is null && (input is null ? view.Available!.Branches.Count > 1 : WorkflowStartViewState.Choices(input).Count > 0);
            lines.Add(new(marker, new Fragment(name + new string(' ', Math.Max(0, names - PaneContent.Cells(name))) + "  ", Color.Grey),
                new Fragment(value.Length == 0 ? "(empty)" : choose ? $"< {value} >" : value, value.Length == 0 ? Color.Grey : Color.White, selected)));
        }
        if (about is not null && list < room)
        {
            while (lines.Count < room) lines.Add(PaneLine.Text(""));
            lines.Add(PaneLine.Text(PaneContent.Shorten(" " + about, width), Color.Grey));
        }
    }

    /// <summary>What would start, in full: long values take several lines, and the whole can be scrolled.</summary>
    private static List<PaneLine> Summary(WorkflowStartViewState view, int room, int width)
    {
        List<(string Name, string Value)> items = [("Repository", view.Repository!.ToString()), ("Workflow", $"{view.Workflow!.Name} ({view.Workflow.File})"), ("Branch", view.Branch),
            .. view.Workflow.Inputs.Select(input => (input.Name, view.Value(input) is { Length: > 0 } value ? value : "(empty)"))];
        int names = Math.Min(items.Max(item => PaneContent.Cells(item.Name)), Math.Max(10, width / 3));
        List<PaneLine> rows = [];
        foreach ((string name, string value) in items)
        {
            string label = PaneContent.Shorten(name, names);
            foreach (string part in Wrap(PaneContent.Clean(value), Math.Max(2, width - names - 5)))
            {
                rows.Add(new(new Fragment($"  {label}{new string(' ', Math.Max(0, names - PaneContent.Cells(label)))}  ", Color.Grey), new Fragment(part)));
                label = "";
            }
        }
        int top = view.ShowSummary(rows.Count, room, width);
        return [.. rows.Skip(top).Take(room)];
    }

    private static IEnumerable<string> Wrap(string text, int width)
    {
        var line = new System.Text.StringBuilder();
        int used = 0;
        foreach (System.Text.Rune rune in text.EnumerateRunes())
        {
            string character = rune.ToString();
            int cells = PaneContent.Cells(character);
            if (used + cells > width) { yield return line.ToString(); line.Clear(); used = 0; }
            line.Append(character);
            used += cells;
        }
        yield return line.ToString();
    }

    private static string About(WorkflowInput input)
    {
        string type = input.Type switch
        {
            WorkflowInputType.Boolean => "true or false",
            WorkflowInputType.Number => "number",
            WorkflowInputType.Environment => "environment",
            WorkflowInputType.Choice => "choice of " + string.Join(", ", input.Options),
            _ => "text",
        };
        return $"{(string.IsNullOrWhiteSpace(input.Description) ? input.Name : input.Description)}  ({type}{(input.Required ? ", required" : "")}{(string.IsNullOrEmpty(input.Default) ? "" : ", default " + input.Default)})";
    }

    /// <summary>The end of a long text, where it is typed.</summary>
    private static string Tail(string text, int width)
    {
        int start = Math.Max(0, text.Length - Math.Max(1, width));
        return start > 0 && char.IsLowSurrogate(text[start]) ? text[(start + 1)..] : text[start..];
    }

    private static int Start(WorkflowStartViewState view, int rows) => Math.Max(0, Math.Min(view.Selected - rows / 2, view.Rows - rows));
}
