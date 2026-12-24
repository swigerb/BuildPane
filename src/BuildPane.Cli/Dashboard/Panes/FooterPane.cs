using BuildPane.Core.Models;
using Spectre.Console;
using Spectre.Console.Rendering;

namespace BuildPane.Cli.Dashboard.Panes;

internal static class FooterPane
{
    public static IRenderable Render(DashboardMode mode, int width)
    {
        string quit = mode == DashboardMode.Attached ? "Detach" : "Quit";
        string keys = width < 120
            ? (width < 65 ? $"[Q]{quit} [P]Pause [F]Filter [H]Hist [N]Next [R]Rest [?] ↑↓"
                : $"[Q]{quit} [P]Pause [F]Filter [H]Hist [N]Next [R]Rest [?] ↑↓ Pg End")
            : $"[Q] {quit}  [P] Pause/Resume  [F] Filter  [H] History/Stats  [N] Next runner  [R] Restart  [?] Help  ↑↓/PgUp/PgDn/End: scroll";
        return new PaneContent("", [PaneLine.Text(keys, Color.Cyan1)], 1, false);
    }
}
