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
            ? (width < 75 ? $"[Q]{quit} [P]Pause [F]Filter [H]Hist [N]Next [R] [D] [?]"
                : $"[Q]{quit} [P]Pause [F]Filter [H]History [N]Next [R]Restart [D]Drain [?]Help")
            : $"[Q] {quit}  [P] Pause/Resume  [F] Filter  [H] History  [N] Next  [R] Restart  [D] Drain/Resume  [?] Help";
        return new PaneContent("", [PaneLine.Text(keys, Color.Cyan1)], 1, false);
    }
}
