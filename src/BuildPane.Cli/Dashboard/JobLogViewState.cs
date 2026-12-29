using BuildPane.Core.Abstractions;
using BuildPane.Core.Models;

namespace BuildPane.Cli.Dashboard;

/// <summary>The full log of one finished job, shown instead of its details on the History tab.</summary>
public sealed class JobLogViewState
{
    /// <summary>Null when the view is closed.</summary>
    public JobExecution? Job { get; private set; }

    /// <summary>Null while it is read, and when there is none.</summary>
    public IReadOnlyList<JobLogLine>? Lines { get; private set; }
    public string? Message { get; private set; }
    public int Top { get; private set; }

    /// <summary>How many characters are cut off on the left.</summary>
    public int Column { get; private set; }
    public string? Search { get; private set; }

    /// <summary>The search text while it is typed.</summary>
    public string? Input { get; private set; }

    /// <summary>Index of the line that was found last.</summary>
    public int? Found { get; private set; }

    /// <summary>How many lines fit, as of the last frame.</summary>
    public int Rows { get; set; } = 1;

    public void Open(JobExecution job)
    {
        Close();
        Job = job;
        Message = "Reading the log...";
    }

    public void Close()
    {
        Job = null;
        Lines = null;
        Message = Search = Input = null;
        Found = null;
        Top = Column = 0;
    }

    public void Set(Guid job, IReadOnlyList<JobLogLine>? lines, string? message)
    {
        // The answer can arrive after the view was closed or opened for another job.
        if (Job?.Id != job) return;
        Lines = lines;
        Message = message;
    }

    public void Move(int delta) => Top = (int)Math.Clamp((long)Top + delta, 0, Math.Max(0, (Lines?.Count ?? 0) - Rows));
    public void Shift(int delta) => Column = Math.Clamp(Column + delta, 0, 100_000);

    public void StartInput() => (Input, Message) = ("", null);
    public void CancelInput() => Input = null;
    public void Type(char value) { if (Input is { Length: < 200 }) Input += value; }
    public void Erase() { if (Input is { Length: > 0 }) Input = Input[..^1]; }

    public void Submit()
    {
        string text = Input ?? "";
        Input = null;
        // As in other viewers, an empty search repeats the last one.
        if (text.Length > 0) (Search, Found) = (text, null);
        Find(1);
    }

    public bool ClearSearch()
    {
        if (Search is null) return false;
        Search = Message = null;
        Found = null;
        return true;
    }

    /// <summary>Goes to the next (1) or previous (-1) line with the text, and on from the other end.</summary>
    public void Find(int direction)
    {
        if (Search is null || Lines is not { Count: > 0 } lines) return;
        int start = Found ?? Math.Min(Top, lines.Count - 1) - direction;
        for (int step = 1; step <= lines.Count; step++)
        {
            int index = (int)((((long)start + (long)direction * step) % lines.Count + lines.Count) % lines.Count);
            if (!lines[index].Matches(Search)) continue;
            Message = Found is not null && (direction > 0 ? index <= Found : index >= Found) ? (direction > 0 ? "Continued at the top." : "Continued at the end.") : null;
            Found = index;
            if (index < Top || index >= Top + Rows) { Top = 0; Move(index - Rows / 2); }
            // Show the text itself when it is far to the right.
            int position = lines[index].Text.IndexOf(Search, StringComparison.OrdinalIgnoreCase);
            Column = position + Search.Length > 60 ? Math.Max(0, position - 20) : 0;
            return;
        }
        Found = null;
        Message = $"No line contains '{Search}'.";
    }
}
