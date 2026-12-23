using BuildPane.Core.Models;

namespace BuildPane.Cli.Dashboard;

public sealed class LogBuffer(int capacity = 2000)
{
    private readonly int capacity = capacity > 0 ? capacity : throw new ArgumentOutOfRangeException(nameof(capacity));
    private readonly List<LogEntry> entries = [];
    private IReadOnlyList<LogEntry>? frozen;
    private bool warningsOnly;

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

    public void SetPaused(bool paused) => frozen = paused ? entries.ToArray() : null;

    public void SetWarningsOnly(bool warningsOnly) => this.warningsOnly = warningsOnly;

    public IReadOnlyList<LogEntry> Visible() => frozen is null ? Filter() : Filter(frozen);

    private LogEntry[] Filter(IEnumerable<LogEntry>? source = null) => (source ?? entries)
        .Where(entry => !warningsOnly || entry.Severity is LogSeverity.Warning or LogSeverity.Error)
        .ToArray();
}
