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
        view.SyncCancel(snapshot);
        int headerHeight = Math.Min(HeaderPane.Height(snapshot, width, view.VisibleNotice), height);
        int footerHeight = height > headerHeight ? 1 : 0;
        int remaining = height - headerHeight - footerHeight;
        int logHeight = remaining >= 8
            ? width < 75 ? Math.Min(7, remaining - 5) : width < 120 ? Math.Min(11, remaining - 5)
                : Math.Clamp(height / 2, 8, 17)
            : remaining >= 4 ? 3 : 0;
        int mainHeight = remaining - logHeight;
        var root = new Layout("root");
        var rows = new List<Layout> { new Layout("header", HeaderPane.Render(snapshot, view.Mode, width, view.VisibleNotice)).Size(headerHeight) };
        if (mainHeight > 0)
        {
            var main = new Layout("main");
            if (view.HelpOpen)
            {
                main.Update(HelpPane.Render(mainHeight));
            }
            else if (view.HistoryOpen)
            {
                main.Update(HistoryPane.Render(snapshot, view, mainHeight, width));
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
            rows.Add(new Layout("logs", LogPane.Render(view, logHeight, view.LogRunner(snapshot), width)).Size(logHeight));
        }
        if (footerHeight > 0)
        {
            rows.Add(new Layout("footer", FooterPane.Render(view.Mode, width)).Size(footerHeight));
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
