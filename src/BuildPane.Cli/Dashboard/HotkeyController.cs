using BuildPane.Cli.Dashboard.Panes;
using BuildPane.Cli.Machines;
using BuildPane.Core.Models;

namespace BuildPane.Cli.Dashboard;

public sealed class HotkeyController(IKeyReader keys)
{
    private const string TooSmall = "Enlarge the terminal to answer.";
    private const string RestartWaits = "Restart waits for an idle runner; the active job is still running.";

    public bool QuitRequested { get; private set; }
    public bool HistoryRequested => historyRequests.Count > 0;
    public bool RerunRequested => rerunRequests.Count > 0;
    public IReadOnlyList<Guid> HistoryRequests => historyRequests;
    public IReadOnlyList<Guid> RerunRequests => rerunRequests;
    /// <summary>Confirmed actions on builds, for the dashboard to carry out.</summary>
    public IReadOnlyList<(WorkflowRun Run, BuildAction Action)> BuildRequests => buildRequests;
    public IReadOnlyList<(long RunId, string Url)> BrowserRequests => browserRequests;
    /// <summary>Names of machines to connect to right away.</summary>
    public IReadOnlyList<string> MachineRetries => machineRetries;
    /// <summary>Jobs whose full log was asked for.</summary>
    public IReadOnlyList<JobExecution> LogRequests => logRequests;
    /// <summary>Jobs on GitHub whose log was asked for.</summary>
    public IReadOnlyList<WorkflowJob> BuildLogRequests => buildLogRequests;
    /// <summary>Confirmed changes to all runners: whether to pause or to resume them.</summary>
    public IReadOnlyList<(bool Pause, IReadOnlyList<string> Runners)> AllRequests => allRequests;
    public void ResetAllRequests() => allRequests.Clear();
    private readonly List<(bool, IReadOnlyList<string>)> allRequests = [];
    private readonly List<WorkflowJob> buildLogRequests = [];
    private readonly List<JobExecution> logRequests = [];
    private readonly List<string> machineRetries = [];
    private readonly List<(WorkflowRun, BuildAction)> buildRequests = [];
    private readonly List<(long, string)> browserRequests = [];
    private readonly List<Guid> historyRequests = [];
    private readonly List<Guid> rerunRequests = [];
    /// <summary>Whether the last <see cref="Poll"/> read a key, which can change what is shown.</summary>
    public bool KeysRead { get; private set; }
    public void ResetQuit() { QuitRequested = false; }
    public void ResetBuildRequests() { buildRequests.Clear(); browserRequests.Clear(); buildLogRequests.Clear(); }
    public void ResetMachineRetries() => machineRetries.Clear();
    public void ResetHistoryRequests() { historyRequests.Clear(); rerunRequests.Clear(); logRequests.Clear(); }

    public DashboardCommand? Handle(ConsoleKeyInfo key, DashboardSnapshot local, DashboardViewState view)
    {
        DashboardSnapshot snapshot = view.Visible(local);
        if (view.ShownLog is { } log && HandleJobLog(key, log, view)) return null;
        if (view.Tab == DashboardTab.Builds && view.Builds.Start.IsOpen && HandleStart(key, view)) return null;
        // An answer that arrives just after the job ended must not act as an ordinary key.
        if (view.SyncCancel(snapshot) && (key.Key == ConsoleKey.Escape || char.ToUpperInvariant(key.KeyChar) is 'Y' or 'N')) return null;
        if (view.CancelRequest is { } request)
        {
            // Any other key withdraws the question, then does what it always does.
            view.ClearCancel();
            if (key.Key == ConsoleKey.Escape || char.ToUpperInvariant(key.KeyChar) == 'N') return null;
            if (char.ToUpperInvariant(key.KeyChar) == 'Y')
            {
                if (!view.CancelVisible) { view.SetNotice(TooSmall); return null; }
                view.SetNotice("Cancel requested.");
                return new DashboardCommand(DashboardCommandKind.CancelJob, request.RunnerId, JobId: request.JobId);
            }
        }
        if (view.MachineRequest is { } change)
        {
            view.ClearMachine();
            char answer = char.ToUpperInvariant(key.KeyChar);
            if (key.Key == ConsoleKey.Escape || answer == 'N') return null;
            if (answer == 'Y')
            {
                RunnerState changed = snapshot.Runners.First(item => item.RunnerId == change.Command.RunnerId);
                if (!view.CancelVisible) view.SetNotice(TooSmall);
                else if (change.Command.Kind == DashboardCommandKind.RestartRunner && changed.Status is RunnerStatus.Busy or RunnerStatus.Draining) view.SetNotice(RestartWaits);
                else
                {
                    view.SetNotice($"{change.Command.Kind switch { DashboardCommandKind.RestartRunner => "Restart", DashboardCommandKind.ResumeRunner => "Resume", _ => "Pause" }} requested on {change.Machine}.");
                    return change.Command;
                }
                return null;
            }
        }
        if (view.AllRequest is { } all)
        {
            // Here, too, any other key withdraws the question.
            view.ClearAll();
            char answer = char.ToUpperInvariant(key.KeyChar);
            if (key.Key == ConsoleKey.Escape || answer == 'N') return null;
            if (answer == 'P' && all.Pause.Count > 0 || answer == 'R' && all.Resume.Count > 0)
            {
                if (!view.CancelVisible) { view.SetNotice(TooSmall); return null; }
                view.SetNotice(answer == 'P' ? "Pause of all runners requested." : "Resume of all runners requested.");
                allRequests.Add((answer == 'P', answer == 'P' ? all.Pause : all.Resume));
                return null;
            }
        }
        bool closed = view.SyncProcesses(snapshot);
        // A key that was meant for the processes must not act on something else.
        if (closed && (key.Key is ConsoleKey.Escape or ConsoleKey.UpArrow or ConsoleKey.DownArrow or ConsoleKey.PageUp or ConsoleKey.PageDown || char.ToUpperInvariant(key.KeyChar) is 'Y' or 'N' or 'K' or 'T')) return null;
        if (view.Processes.Target is { } shown && HandleProcesses(key, shown, view, out DashboardCommand? end)) return end;
        if (key.Key == ConsoleKey.Tab || key.KeyChar == '\t')
        {
            view.MoveTab(key.Modifiers.HasFlag(ConsoleModifiers.Shift) ? -1 : 1);
            return null;
        }
        if (DashboardTabs.ForKey(key.KeyChar) is { } tab) { view.SelectTab(tab); return null; }
        if ((view.LostRunner is not null && view.Tab == DashboardTab.Runners || view.SelectedRunnerRemoved(snapshot)) && char.ToUpperInvariant(key.KeyChar) is ('R' or 'D' or 'C' or 'T'))
        {
            // Never act on another runner that the user has not seen selected yet.
            string gone = view.Disconnected(view.LostRunner ?? view.FocusedRunnerId) ?? "The selected runner was removed.";
            view.SyncRunners(snapshot);
            view.AcceptSelection();
            view.SetNotice(gone);
            return null;
        }
        if (view.Tab == DashboardTab.Runners)
        {
            view.SyncRunners(snapshot);
            switch (key.Key)
            {
                case ConsoleKey.Escape: view.SelectTab(DashboardTab.Overview); return null;
                case ConsoleKey.UpArrow: view.MoveRunner(snapshot, -1); return null;
                case ConsoleKey.DownArrow: view.MoveRunner(snapshot, 1); return null;
                case ConsoleKey.PageUp: view.MoveRunner(snapshot, -8); return null;
                case ConsoleKey.PageDown: view.MoveRunner(snapshot, 8); return null;
                case ConsoleKey.Enter: view.OpenRunner(local); return null;
            }
        }
        if (view.Tab == DashboardTab.Builds && HandleBuilds(key, snapshot, view)) return null;
        if (view.Tab == DashboardTab.Machines)
        {
            if (ActsOnMachine(key, local, view)) return Handle(key, local, view);
            if (HandleMachines(key, local, view)) return null;
        }
        if (view.HistoryOpen)
        {
            view.SyncHistory(snapshot);
            if (view.HelpOpen && (key.Key is ConsoleKey.Escape or ConsoleKey.Enter || char.ToUpperInvariant(key.KeyChar) is 'X' or 'Y' or 'N' or 'L'))
            {
                // Help covers the runs, so uncover them before a key acts on one.
                view.ToggleHelp();
                return null;
            }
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
            if (char.ToUpperInvariant(key.KeyChar) == 'L' && view.HistorySelection is not null && !view.HistoryConfirm && view.SelectedHistoryJob(snapshot) is { } logged)
            {
                view.JobLog.Open(logged);
                logRequests.Add(logged);
                return null;
            }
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
        char letter = char.ToUpperInvariant(key.KeyChar);
        // The machine that a runner key acts on, unless it is this computer.
        string? on = view.Machine;
        if (letter is 'R' or 'D' or 'C' || letter == 'T' && !view.HistoryOpen)
        {
            MachineProfile? other = view.Machines.Find(view.FocusedRunner(snapshot)?.RunnerId)?.Machine.Profile;
            on = other?.Name ?? on;
            if (letter == 'T')
            {
                if (other is not null) { view.SetNotice($"To see its processes run: buildpane watch --machine {on}"); return null; }
            }
            else if (other?.ViewOnly ?? view.MachineViewOnly) { view.SetNotice(MachineSource.Notice(on!)); return null; }
        }
        switch (letter)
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
            case 'T':
                RunnerState? running = view.FocusedRunner(snapshot);
                if (view.HistoryOpen || view.Tab == DashboardTab.Builds) return null;
                if (running?.CurrentJob is not { CompletedAt: null } active) view.SetNotice("The runner has no active job.");
                else
                {
                    if (view.HelpOpen) view.ToggleHelp();
                    view.Processes.Open(running, active, on);
                }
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
                    view.SetNotice(RestartWaits);
                }
                else if (on is not null) view.AskMachine(new(DashboardCommandKind.RestartRunner, runner.RunnerId), on, "Restart a runner", runner);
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
                else if (on is not null)
                {
                    bool resume = DashboardViewState.UserPaused(target);
                    view.AskMachine(new(resume ? DashboardCommandKind.ResumeRunner : DashboardCommandKind.PauseRunner, target.RunnerId), on, resume ? "Resume a runner" : "Pause a runner", target);
                }
                else if (DashboardViewState.UserPaused(target))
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
            case 'A':
                if (view.MachineViewOnly) { view.SetNotice(MachineSource.Notice(view.Machine!)); return null; }
                if (local.Runners.Count == 0) view.SetNotice("There are no runners.");
                else if (view.CancelVisible) view.AskAll(local.Runners, view.Machine);
                return null;
            case 'C':
                RunnerState? busy = view.FocusedRunner(snapshot);
                if (!view.CancelVisible) return null;
                if (view.HistoryOpen) view.SetNotice("Close history with H before canceling a job.");
                else if (snapshot.Runners.Count > 1 && view.LogRunner(snapshot) is null) view.SetNotice("Select a runner with N before canceling its job.");
                else if (busy is null) view.SetNotice("No runner selected.");
                else if (busy.CurrentJob is { CompletedAt: null } job) view.AskCancel(busy, job, on);
                else view.SetNotice("The runner has no active job to cancel.");
                return null;
            default:
                return null;
        }
    }

    private bool HandleJobLog(ConsoleKeyInfo key, JobLogViewState log, DashboardViewState view)
    {
        if (view.HelpOpen && key.Key == ConsoleKey.Escape) { view.ToggleHelp(); return true; }
        // Help covers the log, so only the keys that lead elsewhere work.
        if (view.HelpOpen) return !LeavesPane(key);
        if (log.Input is not null)
        {
            // Letters are text here, not keys of the dashboard.
            if (key.Key == ConsoleKey.Escape) log.CancelInput();
            else if (key.Key == ConsoleKey.Enter) log.Submit();
            else if (key.Key == ConsoleKey.Backspace) log.Erase();
            else if (!char.IsControl(key.KeyChar)) log.Type(key.KeyChar);
            return true;
        }
        switch (key.Key)
        {
            case ConsoleKey.Escape: if (!log.ClearSearch()) log.Close(); return true;
            case ConsoleKey.UpArrow: log.Move(-1); return true;
            case ConsoleKey.DownArrow: log.Move(1); return true;
            case ConsoleKey.PageUp: log.Move(-log.Rows); return true;
            case ConsoleKey.PageDown: log.Move(log.Rows); return true;
            case ConsoleKey.Home: log.Move(int.MinValue); return true;
            case ConsoleKey.End: log.Move(int.MaxValue); return true;
            case ConsoleKey.LeftArrow: log.Shift(-20); return true;
            case ConsoleKey.RightArrow: log.Shift(20); return true;
        }
        switch (key.KeyChar)
        {
            case '/': log.StartInput(); return true;
            case 'n': log.Find(1); return true;
            case 'N': log.Find(-1); return true;
            case 'e': log.FindError(1); return true;
            case 'E': log.FindError(-1); return true;
            case 'l' or 'L': log.Close(); return true;
            case 'o' or 'O': if (log.Page is { } page) browserRequests.Add(page); return true;
        }
        // The rest acts on runners or on the live output, which are not shown.
        return !LeavesPane(key);
    }

    private static bool HandleStart(ConsoleKeyInfo key, DashboardViewState view)
    {
        WorkflowStartViewState start = view.Builds.Start;
        if (view.HelpOpen && key.Key == ConsoleKey.Escape) { view.ToggleHelp(); return true; }
        if (view.HelpOpen) return !LeavesPane(key);
        if (start.Discarding)
        {
            if (key.Key is ConsoleKey.Enter or ConsoleKey.Escape) start.Escape();
            return true;
        }
        if (start.Input is not null)
        {
            // Letters are text here, not keys of the dashboard.
            if (key.Key == ConsoleKey.Escape) start.Escape();
            else if (key.Key == ConsoleKey.Enter) start.Enter();
            else if (key.Key == ConsoleKey.Backspace) start.Erase();
            else if (!char.IsControl(key.KeyChar)) start.Type(key.KeyChar);
            return true;
        }
        if (start.Step == StartStep.Confirm)
        {
            // Only Y starts it, so a stray Enter does nothing.
            if (char.ToUpperInvariant(key.KeyChar) == 'Y') { if (view.Builds.Visible) start.Confirm(); }
            else if (key.Key is ConsoleKey.UpArrow or ConsoleKey.PageUp) start.Move(key.Key == ConsoleKey.UpArrow ? -1 : -8);
            else if (key.Key is ConsoleKey.DownArrow or ConsoleKey.PageDown) start.Move(key.Key == ConsoleKey.DownArrow ? 1 : 8);
            else if (key.Key == ConsoleKey.Escape || char.ToUpperInvariant(key.KeyChar) == 'N') start.Escape();
            else return !LeavesPane(key);
            return true;
        }
        switch (key.Key)
        {
            case ConsoleKey.Escape: start.Escape(); return true;
            case ConsoleKey.UpArrow: start.Move(-1); return true;
            case ConsoleKey.DownArrow: start.Move(1); return true;
            case ConsoleKey.PageUp: start.Move(-8); return true;
            case ConsoleKey.PageDown: start.Move(8); return true;
            case ConsoleKey.LeftArrow: start.Change(-1); return true;
            case ConsoleKey.RightArrow or ConsoleKey.Spacebar: start.Change(1); return true;
            case ConsoleKey.Enter: start.Enter(); return true;
        }
        if (key.KeyChar == ' ') { start.Change(1); return true; }
        return !LeavesPane(key);
    }

    /// <summary>Keys that show something else, and so still work over a log or a form.</summary>
    private static bool LeavesPane(ConsoleKeyInfo key)
    {
        return key.Key == ConsoleKey.Tab || key.KeyChar is '\t' or '?' || char.ToUpperInvariant(key.KeyChar) is 'Q' or 'H' || DashboardTabs.ForKey(key.KeyChar) is not null;
    }

    private static bool HandleProcesses(ConsoleKeyInfo key, (string RunnerId, Guid JobId) target, DashboardViewState view, out DashboardCommand? command)
    {
        ProcessesViewState processes = view.Processes;
        char letter = char.ToUpperInvariant(key.KeyChar);
        command = null;
        if (processes.Confirming is { } asked)
        {
            // Only Y acts. Other keys withdraw the question, then do what they always do.
            bool visible = processes.Visible;
            processes.ClearConfirmation();
            if (letter == 'Y')
            {
                if (!visible) return true;
                view.SetNotice($"Ending {asked.Name}.");
                command = new(DashboardCommandKind.EndProcess, target.RunnerId, JobId: target.JobId, Process: asked.Reference);
                return true;
            }
            if (key.Key == ConsoleKey.Escape || letter == 'N') return true;
        }
        switch (key.Key)
        {
            case ConsoleKey.Escape: if (view.HelpOpen) view.ToggleHelp(); else processes.Close(); return true;
            case ConsoleKey.UpArrow: processes.Move(-1); return true;
            case ConsoleKey.DownArrow: processes.Move(1); return true;
            case ConsoleKey.PageUp: processes.Move(-8); return true;
            case ConsoleKey.PageDown: processes.Move(8); return true;
            case ConsoleKey.Enter: return true;
        }
        switch (letter)
        {
            case 'T': processes.Close(); return true;
            case 'K':
                if (view.MachineViewOnly) view.SetNotice(MachineSource.Notice(view.Machine!));
                else processes.Ask();
                return true;
            default: return false;
        }
    }

    private bool HandleBuilds(ConsoleKeyInfo key, DashboardSnapshot snapshot, DashboardViewState view)
    {
        BuildsViewState builds = view.Builds;
        char letter = char.ToUpperInvariant(key.KeyChar);
        if (view.HelpOpen && letter is not ('?' or 'Q' or 'P' or 'F' or 'H'))
        {
            // Help covers the builds, so uncover them before a key acts on one.
            view.ToggleHelp();
            if (key.Key == ConsoleKey.Escape) return true;
        }
        if (builds.Confirming is { } question)
        {
            // Only Y acts, so a stray Enter cancels nothing. The question has to be answered or left before other keys work.
            if (letter == 'Y' && builds.Visible) buildRequests.Add((question.Run, question.Action));
            else if (key.Key != ConsoleKey.Escape && letter is not ('N' or 'Y')) return letter != 'Q';
            builds.ClearConfirmation();
            return true;
        }
        switch (key.Key)
        {
            case ConsoleKey.Escape: if (!builds.Escape()) view.SelectTab(DashboardTab.Overview); return true;
            case ConsoleKey.UpArrow: builds.Move(-1); return true;
            case ConsoleKey.DownArrow: builds.Move(1); return true;
            case ConsoleKey.PageUp: builds.Move(-8); return true;
            case ConsoleKey.PageDown: builds.Move(8); return true;
            case ConsoleKey.Enter:
                if (builds.Opened is null) builds.Open();
                else if (builds.SelectedJob is not { } job) return true;
                else if (BuildsPane.HasLog(job))
                {
                    builds.Log.Open(job);
                    buildLogRequests.Add(job);
                }
                // Only the browser shows the output of a job that runs elsewhere.
                else if (!(job is { RunnerKind: BuildRunnerKind.Local, State: BuildState.Running } && view.ShowRunner(snapshot, job.RunnerId!)))
                    browserRequests.Add((job.RunId, job.Url));
                return true;
        }
        switch (letter)
        {
            case 'O': if (builds.SelectedRun is { } run) browserRequests.Add((run.Id, run.Url)); return true;
            case 'X': if (builds.Visible) builds.Ask(BuildAction.RerunFailedJobs); return true;
            case 'C': if (builds.Visible) builds.Ask(BuildAction.CancelRun); return true;
            case 'W':
                if (builds.Snapshot is not { Repositories.Count: > 0 } known) view.SetNotice("No repositories to start a workflow in.");
                else builds.Start.Open(known.Repositories, builds.SelectedRun?.Repository);
                return true;
            // These act on a runner, and this tab shows none.
            case 'R' or 'D' or 'N': return true;
            default: return false;
        }
    }

    /// <summary>Selects the only runner of the selected machine in the Runners tab, where the key then asks about it.</summary>
    /// <returns>False when there is no such runner, after saying what to do instead.</returns>
    private static bool ActsOnMachine(ConsoleKeyInfo key, DashboardSnapshot local, DashboardViewState view)
    {
        char letter = char.ToUpperInvariant(key.KeyChar);
        if (letter is not ('R' or 'D' or 'C') || view.HelpOpen || view.Machines.Selected is not { } machine) return false;
        string name = machine.Profile.Name;
        if (machine.Snapshot is null) view.SetNotice($"{name} is not connected.");
        else if (machine.Profile.ViewOnly) view.SetNotice(MachineSource.Notice(name));
        else if (!view.ShowRunners(local, machine)) view.SetNotice("This machine has no runners.");
        else if (machine.Snapshot.Runners.Count == 1) return true;
        else view.SetNotice($"Select a runner of {name}, then press {letter} again.");
        return false;
    }

    private bool HandleMachines(ConsoleKeyInfo key, DashboardSnapshot local, DashboardViewState view)
    {
        MachinesViewState machines = view.Machines;
        switch (key.Key)
        {
            case ConsoleKey.Escape: if (view.HelpOpen) view.ToggleHelp(); else view.SelectTab(DashboardTab.Overview); return true;
            case ConsoleKey.UpArrow: machines.Move(-1); return true;
            case ConsoleKey.DownArrow: machines.Move(1); return true;
            case ConsoleKey.PageUp: machines.Move(-8); return true;
            case ConsoleKey.PageDown: machines.Move(8); return true;
            case ConsoleKey.Enter:
                if (machines.Selected is { Snapshot: null } missing) machineRetries.Add(missing.Profile.Name);
                else if (!view.ShowRunners(local, machines.Selected)) view.SetNotice("This machine has no runners.");
                return true;
        }
        // These act on a runner of this computer or on a build, and this tab selects neither.
        return char.ToUpperInvariant(key.KeyChar) is 'R' or 'D' or 'N' or 'C' or 'T' or 'X' or 'O';
    }

    public IEnumerable<DashboardCommand> Poll(DashboardSnapshot snapshot, DashboardViewState view)
    {
        KeysRead = false;
        while (keys.TryReadKey(out ConsoleKeyInfo key))
        {
            KeysRead = true;
            DashboardCommand? command = Handle(key, snapshot, view);
            if (command is not null)
            {
                yield return command;
            }
        }
    }
}
