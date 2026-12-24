using BuildPane.Core.Models;

namespace BuildPane.Cli.Dashboard;

public sealed class HotkeyController(IKeyReader keys)
{
    public bool QuitRequested { get; private set; }
    public void ResetQuit() { QuitRequested = false; }

    public DashboardCommand? Handle(ConsoleKeyInfo key, DashboardSnapshot snapshot, DashboardViewState view)
    {
        switch (key.Key)
        {
            case ConsoleKey.UpArrow:
                if (view.Paused) view.Logs.Scroll(1);
                return null;
            case ConsoleKey.DownArrow:
                if (view.Paused) view.Logs.Scroll(-1);
                return null;
            case ConsoleKey.PageUp:
                if (view.Paused) view.Logs.ScrollPage(1);
                return null;
            case ConsoleKey.PageDown:
                if (view.Paused) view.Logs.ScrollPage(-1);
                return null;
            case ConsoleKey.End:
                view.GoLive();
                return null;
        }
        switch (char.ToUpperInvariant(key.KeyChar))
        {
            case 'Q':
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
                if (snapshot.Runners.Count > 1 && view.LogRunner(snapshot) is null)
                {
                    view.SetNotice("Select a runner with N before restarting.");
                    return null;
                }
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
            case 'D':
                RunnerState? target = view.FocusedRunner(snapshot);
                if (snapshot.Runners.Count > 1 && view.LogRunner(snapshot) is null)
                {
                    view.SetNotice("Select a runner with N before pausing or resuming.");
                    return null;
                }
                if (target is null) view.SetNotice("No runner selected.");
                else if (target.Status == RunnerStatus.Paused || target.Status == RunnerStatus.Draining)
                {
                    view.SetNotice("Resume requested.");
                    return new DashboardCommand(DashboardCommandKind.ResumeRunner, target.RunnerId);
                }
                else
                {
                    view.SetNotice("Pause requested.");
                    return new DashboardCommand(DashboardCommandKind.PauseRunner, target.RunnerId);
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
