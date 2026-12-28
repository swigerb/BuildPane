using BuildPane.Core.Abstractions;

namespace BuildPane.Runner.Supervision;

/// <summary>One sample of all processes, arranged by parent.</summary>
internal sealed class ProcessTree
{
    private readonly Dictionary<int, ProcessUsage> all = [];
    private readonly ILookup<int, ProcessUsage> children;

    internal ProcessTree(IReadOnlyList<ProcessUsage> sample)
    {
        foreach (ProcessUsage process in sample) all[process.Id] = process;
        children = all.Values.ToLookup(process => process.ParentId);
    }

    internal ProcessUsage? Find(int id) => all.TryGetValue(id, out ProcessUsage process) ? process : null;

    /// <summary>An older process below a newer one only has a parent id that was reused.</summary>
    internal IEnumerable<ProcessUsage> Children(ProcessUsage parent) => children[parent.Id].Where(child => child.Started >= parent.Started && child.Id != parent.Id);

    /// <summary>A process and everything below it, parents first, with the distance from the root.</summary>
    internal IEnumerable<(ProcessUsage Process, int Depth)> Below(ProcessUsage root)
    {
        var seen = new HashSet<int> { root.Id };
        var pending = new Stack<(ProcessUsage, int)>([(root, 0)]);
        while (pending.TryPop(out (ProcessUsage Process, int Depth) next))
        {
            yield return next;
            foreach (ProcessUsage child in Children(next.Process).OrderByDescending(child => child.Started).ThenByDescending(child => child.Id))
                if (seen.Add(child.Id)) pending.Push((child, next.Depth + 1));
        }
    }

    /// <summary>
    /// CPU time that a process used since an earlier sample, with what its short-lived children used. When a child ends, its whole
    /// time is added to its parent's, so what earlier samples already counted for it comes off.
    /// </summary>
    internal TimeSpan Used(ProcessUsage process, ProcessTree previous)
    {
        if (previous.Find(process.Id) is not { } old || old.Started != process.Started) return process.Cpu + process.EndedCpu;
        TimeSpan ended = process.EndedCpu - old.EndedCpu;
        if (ended > TimeSpan.Zero) ended -= Gone(old, previous, [old.Id]);
        return Positive(process.Cpu - old.Cpu) + Positive(ended);
    }

    private TimeSpan Gone(ProcessUsage parent, ProcessTree previous, HashSet<int> seen)
    {
        TimeSpan total = TimeSpan.Zero;
        foreach (ProcessUsage child in previous.Children(parent))
            if (!(Find(child.Id) is { } now && now.Started == child.Started) && seen.Add(child.Id)) total += child.Cpu + child.EndedCpu + Gone(child, previous, seen);
        return total;
    }

    private static TimeSpan Positive(TimeSpan value) => value > TimeSpan.Zero ? value : TimeSpan.Zero;

    /// <summary>0-100 across all cores.</summary>
    internal static double Percent(TimeSpan used, TimeSpan passed) => Math.Clamp(100 * used.TotalSeconds / passed.TotalSeconds / Environment.ProcessorCount, 0, 100);
}
