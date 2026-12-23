using BuildPane.Core.Models;
using Spectre.Console;
using Spectre.Console.Rendering;

namespace BuildPane.Cli.Dashboard.Panes;

internal static class FooterPane
{
    public static IRenderable Render(DashboardMode mode, int width)
    {
        string quit = mode == DashboardMode.Attached ? "Detach" : "Quit";
        string keys = width < 100
            ? (width < 65 ? $"[Q]{quit} [P]Pause [F]Filter [H]Hist [N]Next [R]Restart [?]"
                : $"[Q]{quit} [P]Pause [F]Filter [H]History [N]Next [R]Restart [?]Help")
            : $"[Q] {quit}  [P] Pause/Resume  [F] Filter  [H] History/Stats  [N] Next runner  [R] Restart  [?] Help";
        return new PaneContent("", [PaneLine.Text(keys, Color.Cyan1)], 1, false);
    }
}
