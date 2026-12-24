using Spectre.Console;
using Spectre.Console.Rendering;

namespace BuildPane.Cli.Dashboard.Panes;

internal static class HelpPane
{
    public static IRenderable Render(int height) => new PaneContent("Keyboard shortcuts [?] close", [
        PaneLine.Text(" Q  Quit (or Detach from a daemon)", Color.White),
        PaneLine.Text(" P  Pause / Resume log scrolling"),
        PaneLine.Text(" F  Cycle All / Errors & Warnings"),
        PaneLine.Text(" H  Toggle History & Stats"),
        PaneLine.Text(" N  Cycle focused runner"),
        PaneLine.Text(" R  Restart idle runner"),
        PaneLine.Text(" D  Drain/Pause or Resume focused runner"),
        PaneLine.Text(" ?  Toggle this help"),
    ], height);
}
