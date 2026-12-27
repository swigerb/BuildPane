using BuildPane.Core.Models;

namespace BuildPane.Cli.Dashboard;

public sealed class LogBuffer(int capacity = 2000)
{
    private readonly int capacity = capacity > 0 ? capacity : throw new ArgumentOutOfRangeException(nameof(capacity));
    private readonly List<LogEntry> entries = [];
    private IReadOnlyList<LogEntry>? frozen;
    private bool warningsOnly;
    private string? runnerId;
    private int pageSize = 1;
    private int offset;

    public int Offset => offset;
    public int Count => Filter(frozen).Length;

    public void Add(LogEntry entry)
    {
        if (entries.Count > 0 && entries[^1].Sequence >= entry.Sequence)
        {
            return;
        }

        entries.Add(entry);
        if (entries.Count > capacity)
        {
            entries.RemoveAt(0);
        }
    }

    public void SetPaused(bool paused)
    {
        frozen = paused ? entries.ToArray() : null;
        offset = 0;
    }

    public void SetWarningsOnly(bool warningsOnly)
    {
        this.warningsOnly = warningsOnly;
        Clamp();
    }

    public void SetRunner(string? runnerId)
    {
        this.runnerId = runnerId;
        Clamp();
    }

    public void SetPageSize(int size)
    {
        pageSize = Math.Max(1, size);
        Clamp();
    }

    public void Scroll(int lines)
    {
        if (frozen is null) return;
        if (lines > 0) offset = (int)Math.Min((long)offset + lines, int.MaxValue);
        else offset = (int)Math.Max((long)offset + lines, 0);
        Clamp();
    }

    public void SetOffset(int value)
    {
        offset = frozen is null ? 0 : Math.Max(0, value);
        Clamp();
    }

    public void ScrollPage(int direction) => Scroll(direction > 0 ? pageSize : direction < 0 ? -pageSize : 0);

    public void GoLive()
    {
        SetPaused(false);
    }

    public IReadOnlyList<LogEntry> Visible() => Filter(frozen);

    public IReadOnlyList<LogEntry> Window(int size)
    {
        SetPageSize(size);
        LogEntry[] filtered = Filter(frozen);
        int end = Math.Max(0, filtered.Length - offset);
        return filtered.Skip(Math.Max(0, end - size)).Take(size).ToArray();
    }

    private void Clamp() => offset = Math.Clamp(offset, 0, Math.Max(0, Count - pageSize));

    private LogEntry[] Filter(IEnumerable<LogEntry>? source = null) => (source ?? entries)
        .Where(entry => !warningsOnly || entry.Severity is LogSeverity.Warning or LogSeverity.Error)
        .Where(entry => runnerId is null || entry.RunnerId == runnerId)
        .ToArray();
}
