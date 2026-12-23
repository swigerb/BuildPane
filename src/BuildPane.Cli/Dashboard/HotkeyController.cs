using BuildPane.Core.Models;

namespace BuildPane.Cli.Dashboard;

public sealed class HotkeyController(IKeyReader keys)
{
    public bool QuitRequested { get; private set; }
    public bool ForceQuitRequested { get; private set; }
    public void ResetQuit() { QuitRequested = false; ForceQuitRequested = false; }

    public DashboardCommand? Handle(ConsoleKeyInfo key, DashboardSnapshot snapshot, DashboardViewState view)
    {
        switch (char.ToUpperInvariant(key.KeyChar))
        {
            case 'Q':
                if (QuitRequested) ForceQuitRequested = true;
                QuitRequested = true;
                return null;
            case 'P':
                view.TogglePause();
                return null;
            case 'F':
                view.ToggleFilter();
                return null;
            case 'H':
                view.ToggleHistory();
                return null;
            case 'N':
                view.CycleRunner(snapshot);
                return null;
            case '?':
                view.ToggleHelp();
                return null;
            case 'R':
                RunnerState? runner = view.FocusedRunner(snapshot);
                if (runner is null)
                {
                    view.SetNotice("No runner selected.");
                }
                else if (runner.Status is RunnerStatus.Busy or RunnerStatus.Draining)
                {
                    view.SetNotice("Restart waits for an idle runner; the active job is still running.");
                }
                else
                {
                    view.SetNotice("Restart requested.");
                    return new DashboardCommand(DashboardCommandKind.RestartRunner, runner.RunnerId);
                }
                return null;
            default:
                return null;
        }
    }

    public IEnumerable<DashboardCommand> Poll(DashboardSnapshot snapshot, DashboardViewState view)
    {
        while (keys.TryReadKey(out ConsoleKeyInfo key))
        {
            DashboardCommand? command = Handle(key, snapshot, view);
            if (command is not null)
            {
                yield return command;
            }
        }
    }
}
