using Spectre.Console;
using Spectre.Console.Rendering;

namespace BuildPane.Cli.Dashboard.Panes;

internal static class HelpPane
{
    public static int FullHeight => Lines.Length + 2;

    public static IRenderable Render(int height) => new PaneContent("Keyboard shortcuts [?] close", Lines, height);

    private static readonly PaneLine[] Lines =
    [
        PaneLine.Text(" Q  Quit (or Detach from a daemon)", Color.White),
        PaneLine.Text(" Tab/Shift+Tab  Next / previous tab; 1-5 jump to a tab"),
        PaneLine.Text(" P  Pause / Resume log scrolling"),
        PaneLine.Text(" Overview, paused: ↑/↓ 1 line; PgUp/PgDn 1 page"),
        PaneLine.Text(" End  Live tail; [PAUSED X/Y] = X back / Y matching"),
        PaneLine.Text(" F  Cycle All / Errors & Warnings"),
        PaneLine.Text(" H  History & Stats; N  Cycle all / focused runner"),
        PaneLine.Text(" History: ↑/↓ select, Enter details, L full log (/ search), X rerun"),
        PaneLine.Text(" Runners: ↑/↓ PgUp/PgDn select, Enter show on Overview, Esc back"),
        PaneLine.Text(" Builds: Enter open or log, O browser, X rerun, C cancel, W start a workflow"),
        PaneLine.Text(" Machines: ↑/↓ select, Enter its runners or try again, R D C its runner (asks first)"),
        PaneLine.Text(" R  Restart idle (select with N); D  Drain/Pause or Resume focused runner"),
        PaneLine.Text(" A  Pause or resume all runners (asks first)"),
        PaneLine.Text(" C  Cancel the focused runner's job; T  Its processes, K ends one (asks first)"),
        PaneLine.Text(" ?  Toggle this help"),
    ];
}
