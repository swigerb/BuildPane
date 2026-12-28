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
            ? (width < 75 ? $"[Q]{quit} [P]Pause [F]Filter [H]Hist [N]Next [R] [D] [C] [?]"
                : $"[Q]{quit} [P]Pause [F]Filter [H]Hist [N]Next [R]Rest [D]Drain [C]Cancel [?]" + (width < 86 ? "" : " ↑↓ Pg End"))
            : $"[Q] {quit}  [P] Pause  [F] Filter  [H] History  [N] Next  [R] Restart  [D] Drain  [C] Cancel" + (width < 132 ? "" : "  [T] Processes") + "  [?] Help  ↑↓ Pg End";
        return new PaneContent("", [PaneLine.Text(keys, Color.Cyan1)], 1, false);
    }
}
