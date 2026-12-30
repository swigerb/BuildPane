using BuildPane.Core.Abstractions;
using BuildPane.Core.Models;

namespace BuildPane.Cli.Dashboard;

/// <summary>The full log of one finished job, shown instead of its details on the History and Builds tabs.</summary>
public sealed class JobLogViewState
{
    /// <summary>Null when the view is closed.</summary>
    public string? Title { get; private set; }

    /// <summary>Where the browser shows it; null for a job of this computer.</summary>
    public (long RunId, string Url)? Page { get; private set; }

    private object? id;
    private bool failed;
    private bool loading;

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

    public void Open(JobExecution job) => Open(job.Id, job.JobName, job.Result == JobResult.Failed, null);
    public void Open(WorkflowJob job) => Open(job.Id, job.Name, job.State == BuildState.Failed, (job.RunId, job.Url));

    private void Open(object id, string title, bool failed, (long, string)? page)
    {
        Close();
        (this.id, Title, this.failed, Page) = (id, title, failed, page);
        loading = true;
        Message = page is null ? "Reading the log..." : "Getting the log from GitHub...";
    }

    public void Close()
    {
        Title = null;
        id = null;
        Page = null;
        Lines = null;
        Message = Search = Input = null;
        Found = null;
        Top = Column = 0;
    }

    /// <param name="job">The ID of the job that was opened.</param>
    public void Set(object job, IReadOnlyList<JobLogLine>? lines, string? message)
    {
        // The answer can arrive after the view was closed or opened for another job.
        if (!Equals(id, job)) return;
        loading = false;
        Lines = lines;
        Message = message;
        // What failed is what the log of a failed job is opened for.
        if (failed && lines?.Any(line => line.IsError) == true)
        {
            FindError(1);
            Message = "The first error. E goes to the next one, Home to the start.";
        }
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
        if (Search is not { } text) return;
        Find(direction, line => line.Matches(text), text, $"No line contains '{text}'.");
    }

    /// <summary>Goes to the next (1) or previous (-1) error.</summary>
    public void FindError(int direction) => Find(direction, line => line.IsError, "##[error]", "The log has no errors.");

    public void Say(string message) { if (!loading) Message = message; }

    private void Find(int direction, Func<JobLogLine, bool> matches, string text, string none)
    {
        if (Lines is not { Count: > 0 } lines) return;
        int start = Found ?? Math.Min(Top, lines.Count - 1) - direction;
        for (int step = 1; step <= lines.Count; step++)
        {
            int index = (int)((((long)start + (long)direction * step) % lines.Count + lines.Count) % lines.Count);
            if (!matches(lines[index])) continue;
            Message = Found is not null && (direction > 0 ? index <= Found : index >= Found) ? (direction > 0 ? "Continued at the top." : "Continued at the end.") : null;
            Found = index;
            if (index < Top || index >= Top + Rows) { Top = 0; Move(index - Rows / 2); }
            // Show the text itself when it is far to the right.
            int position = lines[index].Text.IndexOf(text, StringComparison.OrdinalIgnoreCase);
            Column = position + text.Length > 60 ? Math.Max(0, position - 20) : 0;
            return;
        }
        Found = null;
        Message = none;
    }
}
