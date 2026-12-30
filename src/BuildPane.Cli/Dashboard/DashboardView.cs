using BuildPane.Cli.Dashboard.Panes;
using BuildPane.Core.Models;
using Spectre.Console;
using Spectre.Console.Rendering;

namespace BuildPane.Cli.Dashboard;

public static class DashboardView
{
    public static IRenderable Render(DashboardSnapshot snapshot, DashboardViewState view, int width, int height, DateTimeOffset now)
    {
        width = Math.Max(1, width);
        height = Math.Max(1, height);
        snapshot = snapshot with { CapturedAt = now };
        view.StampNotice(now);
        view.ExpireNotice(now);
        view.SyncHistory(snapshot);
        DashboardSnapshot shown = view.Visible(snapshot);
        view.SyncCancel(shown);
        view.SyncRunners(shown);
        view.SyncProcesses(shown);
        int headerHeight = Math.Min(HeaderPane.Height(snapshot, width, view.VisibleNotice), height);
        view.CancelVisible = height >= 3 && view.QuestionFits(width);
        int footerHeight = height > headerHeight ? 1 : 0;
        int remaining = height - headerHeight - footerHeight;
        int tabHeight = remaining >= 9 ? 1 : 0;
        remaining -= tabHeight;
        int logHeight = remaining >= 8
            ? width < 75 ? Math.Min(7 - tabHeight, remaining - 5) : width < 120 ? Math.Min(11 - tabHeight, remaining - 5)
                : Math.Min(Math.Clamp(height / 2, 8, 17), remaining - 5)
            : remaining >= 4 ? 3 : 0;
        if (view.HelpOpen && remaining >= 9) logHeight = Math.Clamp(remaining - HelpPane.FullHeight, 3, logHeight);
        else if ((view.Tab is DashboardTab.Runners or DashboardTab.Builds or DashboardTab.Machines || view.Processes.Target is not null) && remaining >= 9) logHeight = Math.Min(logHeight, Math.Max(3, remaining / 3));
        // The log of a finished job takes the place of the live output as well.
        JobLogViewState? jobLog = view.HelpOpen ? null : view.ShownLog;
        if (jobLog is not null) logHeight = 0;
        int mainHeight = remaining - logHeight;
        view.Builds.Visible = mainHeight > 0;
        view.Processes.Visible = mainHeight >= 2 && !view.HelpOpen && view.Processes.Target is not null;
        var root = new Layout("root");
        var rows = new List<Layout> { new Layout("header", HeaderPane.Render(snapshot, view.Mode, width, view.VisibleNotice, view.MachineViewOnly ? view.Machine + " (view only)" : view.Machine, view.Update)).Size(headerHeight) };
        if (tabHeight > 0) rows.Add(new Layout("tabs", TabBar.Render(snapshot, view.Tab, width, view.Machines)).Size(tabHeight));
        if (mainHeight > 0)
        {
            var main = new Layout("main");
            if (view.HelpOpen)
            {
                main.Update(HelpPane.Render(mainHeight));
            }
            else if (jobLog is not null)
            {
                main.Update(JobLogPane.Render(jobLog, mainHeight, width));
            }
            else if (view.HistoryOpen)
            {
                main.Update(HistoryPane.Render(snapshot, view, mainHeight, width));
            }
            else if (view.Processes.Target is not null)
            {
                main.Update(ProcessesPane.Render(view.Processes, mainHeight, width, now));
            }
            else if (view.Tab == DashboardTab.Runners)
            {
                main.Update(RunnersPane.Render(shown, view, mainHeight, width));
            }
            else if (view.Tab == DashboardTab.Builds)
            {
                main.Update(BuildsPane.Render(view.Builds, mainHeight, width, now, snapshot.Alerts));
            }
            else if (view.Tab == DashboardTab.Machines)
            {
                main.Update(MachinesPane.Render(snapshot, view, mainHeight, width, now));
            }
            else if (width >= 100)
            {
                int left = (int)Math.Round(width * 0.6);
                main.SplitColumns(
                    new Layout("job", JobPane.Render(snapshot, view, mainHeight, false, width)).Size(left),
                    new Layout("fleet", FleetPane.Render(snapshot, view, mainHeight, width - left)).Size(width - left));
            }
            else
            {
                main.Update(JobPane.Render(snapshot, view, mainHeight, true, width));
            }
            rows.Add(main.Size(mainHeight));
        }
        if (logHeight > 0)
        {
            rows.Add(new Layout("logs", LogPane.Render(view, logHeight, view.LogRunner(shown), width)).Size(logHeight));
        }
        if (footerHeight > 0)
        {
            rows.Add(new Layout("footer", FooterPane.Render(view.Mode, width, view.MachineViewOnly)).Size(footerHeight));
        }
        root.SplitRows(rows.ToArray());
        return new DashboardFrame(root, width, height);
    }

    private sealed class DashboardFrame(Layout layout, int width, int height) : IRenderable
    {
        public Measurement Measure(RenderOptions options, int maxWidth) => new(Math.Min(width, maxWidth), Math.Min(width, maxWidth));

        public IEnumerable<Segment> Render(RenderOptions options, int maxWidth)
        {
            int available = Math.Min(width, maxWidth);
            if (available <= 0)
            {
                yield break;
            }

            int line = 0;
            foreach (SegmentLine segments in Segment.SplitLines(((IRenderable)layout).Render(options, available), available))
            {
                if (line >= height)
                {
                    yield break;
                }
                if (line > 0)
                {
                    yield return Segment.LineBreak;
                }
                int used = 0;
                foreach (Segment segment in segments)
                {
                    if (used >= available)
                    {
                        break;
                    }
                    if (segment.IsLineBreak)
                    {
                        continue;
                    }
                    int cells = segment.CellCount();
                    if (used + cells > available)
                    {
                        Segment? truncated = Segment.Truncate(segment, available - used);
                        if (truncated is not null)
                        {
                            yield return truncated;
                        }
                        used = available;
                    }
                    else
                    {
                        yield return segment;
                        used += cells;
                    }
                }
                if (used < available)
                {
                    yield return new Segment(new string(' ', available - used));
                }
                line++;
            }
            while (line < height)
            {
                if (line > 0)
                {
                    yield return Segment.LineBreak;
                }
                yield return new Segment(new string(' ', available));
                line++;
            }
        }
    }
}
