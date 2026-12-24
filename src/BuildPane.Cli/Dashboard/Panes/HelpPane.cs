using Spectre.Console;
using Spectre.Console.Rendering;

namespace BuildPane.Cli.Dashboard.Panes;

internal static class HelpPane
{
    public static IRenderable Render(int height) => new PaneContent("Keyboard shortcuts [?] close", [
        PaneLine.Text(" Q  Quit (or Detach from a daemon)", Color.White),
        PaneLine.Text(" P  Pause / Resume log scrolling"),
        PaneLine.Text(" ↑/↓  1 line; PgUp/PgDn 1 page while paused"),
        PaneLine.Text(" End  Live tail; [PAUSED X/Y] = X back / Y matching"),
        PaneLine.Text(" F  Cycle All / Errors & Warnings"),
        PaneLine.Text(" H  History & Stats; N  Cycle all / focused runner"),
        PaneLine.Text(" History: ↑/↓ select, Enter details, Esc back, X rerun"),
        PaneLine.Text(" R  Restart idle (select with N); D  Drain/Pause or Resume focused runner"),
        PaneLine.Text(" ?  Toggle this help"),
    ], height);
}
