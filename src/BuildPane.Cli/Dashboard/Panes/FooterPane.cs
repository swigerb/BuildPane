using BuildPane.Core.Models;
using Spectre.Console;
using Spectre.Console.Rendering;

namespace BuildPane.Cli.Dashboard.Panes;

internal static class FooterPane
{
    public static IRenderable Render(DashboardMode mode, int width)
    {
        string quit = mode == DashboardMode.Attached ? "Detach" : "Quit";
        string keys = width < 140
            ? (width < 75 ? $"[Q]{quit} [P]Pause [F]Filter [H]Hist [N]Next [R] [D] [?] ↑↓"
                : $"[Q]{quit} [P]Pause [F]Filter [H]Hist [N]Next [R]Rest [D]Drain [?] ↑↓ Pg End")
            : $"[Q] {quit}  [P] Pause/Resume  [F] Filter  [H] History/Stats  [N] Next runner  [R] Restart  [D] Drain/Resume  [?] Help  ↑↓ PgUp/PgDn End";
        return new PaneContent("", [PaneLine.Text(keys, Color.Cyan1)], 1, false);
    }
}
