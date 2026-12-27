using BuildPane.Core.Models;

namespace BuildPane.Cli.Dashboard;

public sealed class HotkeyController(IKeyReader keys)
{
    public bool QuitRequested { get; private set; }
    public bool HistoryRequested => historyRequests.Count > 0;
    public bool RerunRequested => rerunRequests.Count > 0;
    public IReadOnlyList<Guid> HistoryRequests => historyRequests;
    public IReadOnlyList<Guid> RerunRequests => rerunRequests;
    private readonly List<Guid> historyRequests = [];
    private readonly List<Guid> rerunRequests = [];
    public void ResetQuit() { QuitRequested = false; }
    public void ResetHistoryRequests() { historyRequests.Clear(); rerunRequests.Clear(); }

    public DashboardCommand? Handle(ConsoleKeyInfo key, DashboardSnapshot snapshot, DashboardViewState view)
    {
        // An answer that arrives just after the job ended must not act as an ordinary key.
        if (view.SyncCancel(snapshot) && (key.Key == ConsoleKey.Escape || char.ToUpperInvariant(key.KeyChar) is 'Y' or 'N')) return null;
        if (view.CancelRequest is { } request)
        {
            // Any other key withdraws the question, then does what it always does.
            view.ClearCancel();
            if (key.Key == ConsoleKey.Escape || char.ToUpperInvariant(key.KeyChar) == 'N') return null;
            if (char.ToUpperInvariant(key.KeyChar) == 'Y')
            {
                view.SetNotice("Cancel requested.");
                return new DashboardCommand(DashboardCommandKind.CancelJob, request.RunnerId, JobId: request.JobId);
            }
        }
        if (key.Key == ConsoleKey.Tab || key.KeyChar == '\t')
        {
            view.MoveTab(key.Modifiers.HasFlag(ConsoleModifiers.Shift) ? -1 : 1);
            return null;
        }
        if (DashboardTabs.ForKey(key.KeyChar) is { } tab) { view.SelectTab(tab); return null; }
        if (view.Tab == DashboardTab.Runners)
        {
            if (view.SelectedRunnerRemoved(snapshot) && char.ToUpperInvariant(key.KeyChar) is ('R' or 'D' or 'C'))
            {
                // Never act on a neighbor that the user has not seen selected yet.
                view.SyncRunners(snapshot);
                view.SetNotice("The selected runner was removed.");
                return null;
            }
            view.SyncRunners(snapshot);
            switch (key.Key)
            {
                case ConsoleKey.Escape: view.SelectTab(DashboardTab.Overview); return null;
                case ConsoleKey.UpArrow: view.MoveRunner(snapshot, -1); return null;
                case ConsoleKey.DownArrow: view.MoveRunner(snapshot, 1); return null;
                case ConsoleKey.PageUp: view.MoveRunner(snapshot, -8); return null;
                case ConsoleKey.PageDown: view.MoveRunner(snapshot, 8); return null;
                case ConsoleKey.Enter: view.OpenRunner(snapshot); return null;
            }
        }
        if (view.HistoryOpen)
        {
            view.SyncHistory(snapshot);
            switch (key.Key)
            {
                case ConsoleKey.Escape: view.EscapeHistory(); return null;
                case ConsoleKey.UpArrow: if (!view.HistoryConfirm) view.MoveHistory(snapshot, -1); return null;
                case ConsoleKey.DownArrow: if (!view.HistoryConfirm) view.MoveHistory(snapshot, 1); return null;
                case ConsoleKey.PageUp: if (view.HistorySelection is not null && !view.HistoryConfirm) view.MoveHistory(snapshot, -8); return null;
                case ConsoleKey.PageDown: if (view.HistorySelection is not null && !view.HistoryConfirm) view.MoveHistory(snapshot, 8); return null;
                case ConsoleKey.Enter:
                    if (view.HistoryConfirm && view.HistorySelection is { } confirmed) { rerunRequests.Add(confirmed); view.SetHistoryConfirmation(false); return null; }
                    if (view.SelectHistory(snapshot) is { } selected) historyRequests.Add(selected.Id);
                    return null;
            }
            if (char.ToUpperInvariant(key.KeyChar) == 'H') { view.ToggleHistory(); return null; }
            if (char.ToUpperInvariant(key.KeyChar) == 'X' && view.HistorySelection is not null && !view.HistoryConfirm)
            {
                view.SetHistoryConfirmation(true);
                return null;
            }
            if (char.ToUpperInvariant(key.KeyChar) == 'Y' && view.HistoryConfirm && view.HistorySelection is { } selection)
            { rerunRequests.Add(selection); view.SetHistoryConfirmation(false); return null; }
            if (char.ToUpperInvariant(key.KeyChar) == 'N' && view.HistoryConfirm) { view.SetHistoryConfirmation(false); return null; }
        }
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
            case 'C':
                RunnerState? busy = view.FocusedRunner(snapshot);
                if (view.HistoryOpen) view.SetNotice("Close history with H before canceling a job.");
                else if (snapshot.Runners.Count > 1 && view.LogRunner(snapshot) is null) view.SetNotice("Select a runner with N before canceling its job.");
                else if (busy is null) view.SetNotice("No runner selected.");
                else if (busy.CurrentJob is { CompletedAt: null } job) view.AskCancel(busy, job);
                else view.SetNotice("The runner has no active job to cancel.");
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
