using BuildPane.Cli.Machines;
using BuildPane.Core.Models;

namespace BuildPane.Cli.Dashboard;

public sealed class DashboardViewState(int logBufferLines = 2000)
{
    public DashboardMode Mode { get; set; }
    public MinuteMultipliers MinuteMultipliers { get; set; } = new();
    public BuildsViewState Builds { get; } = new();
    public MachinesViewState Machines { get; } = new();

    /// <summary>Set when the whole dashboard shows another machine.</summary>
    public string? Machine { get; set; }
    public bool MachineViewOnly { get; set; }
    public ProcessesViewState Processes { get; } = new();
    public DashboardTab Tab { get; private set; }

    /// <summary>The runner that the log pane and runner hotkeys use. The Runners tab has its own selection.</summary>
    public string? FocusedRunnerId => Tab == DashboardTab.Runners ? runnerSelection : overviewFocus;
    public bool Paused { get; private set; }
    public bool WarningsOnly { get; private set; }
    public bool HistoryOpen => Tab == DashboardTab.History;
    /// <summary>Covers the details of the selected run.</summary>
    public JobLogViewState JobLog { get; } = new();

    /// <summary>A newer BuildPane, once one was found.</summary>
    public Core.Models.ReleaseVersion? Update { get; set; }

    /// <summary>The full log that takes the place of the tab, if one is open there.</summary>
    public JobLogViewState? ShownLog => (HistoryOpen ? JobLog : Tab == DashboardTab.Builds && Processes.Target is null ? Builds.Log : null) is { Title: not null } log ? log : null;
    public int HistoryIndex { get; private set; }
    public Guid? HistorySelection { get; private set; }
    public JobExecution? HistoryDetail { get; private set; }
    public bool HistoryLoading { get; private set; }
    public string? HistoryError { get; private set; }
    public bool HistoryConfirm { get; private set; }
    public int HistoryOffset { get; private set; }
    public string? HistoryAction => HistorySelection is { } id && historyActions.TryGetValue(id, out string? action) ? action : null;
    public bool HelpOpen { get; private set; }
    public string? Notice { get; private set; }
    public string? PersistentNotice { get; private set; }
    private DateTimeOffset? noticeUntil;
    private DateTimeOffset? noticeStarted;
    private string? overviewFocus;
    private string? runnerSelection;
    private int runnerIndex;
    private readonly Dictionary<DashboardTab, int> logOffsets = [];
    private Guid? historyAnchor;
    private readonly Dictionary<Guid, JobExecution> historyJobs = [];
    private readonly Dictionary<Guid, string> historyActions = [];
    public void ExpireNotice(DateTimeOffset now) { if (noticeUntil is not null && now >= noticeUntil) { Notice = null; noticeUntil = null; } }
    public LogBuffer Logs { get; } = new(logBufferLines);

    /// <summary>The runners the current tab is about: those of all machines in the Runners tab, elsewhere only its own.</summary>
    public DashboardSnapshot Visible(DashboardSnapshot local) => Tab == DashboardTab.Runners ? Machines.Combine(local) : local;

    public RunnerState? LogRunner(DashboardSnapshot snapshot)
    {
        if (snapshot.Runners.Count == 1) return snapshot.Runners[0];
        if (FocusedRunnerId is not null) return snapshot.Runners.FirstOrDefault(runner => runner.RunnerId == FocusedRunnerId);
        return null;
    }

    public RunnerState? FocusedRunner(DashboardSnapshot snapshot)
    {
        return snapshot.Runners.FirstOrDefault(runner => runner.RunnerId == FocusedRunnerId)
            ?? snapshot.Runners.FirstOrDefault(runner => runner.Status is RunnerStatus.Busy or RunnerStatus.Draining && runner.CurrentJob is not null)
            ?? snapshot.Runners.FirstOrDefault(runner => runner.Status is RunnerStatus.Busy or RunnerStatus.Draining)
            ?? (snapshot.Runners.Count > 0 ? snapshot.Runners[0] : null);
    }

    public void SetNotice(string? notice) { Notice = notice; noticeStarted = notice is null ? null : DateTimeOffset.UtcNow; noticeUntil = null; }
    public void SetPersistentNotice(string? notice) => PersistentNotice = notice;
    /// <summary>The job a pending cancel question is about.</summary>
    public (string RunnerId, Guid JobId)? CancelRequest { get; private set; }
    /// <summary>False when the terminal has too few rows to show the question. Nothing is asked or confirmed then.</summary>
    public bool CancelVisible { get; set; } = true;
    private string? cancelQuestion;
    /// <param name="machine">Set when the runner is on another machine.</param>
    public void AskCancel(RunnerState runner, JobExecution job, string? machine = null)
    {
        HistoryConfirm = false;
        CancelRequest = (runner.RunnerId, job.Id);
        namesMachine = machine is not null;
        cancelQuestion = $"Cancel this job{(machine is null ? "" : " on " + machine)}? [Y] Yes  [N] No: {job.JobName} on {runner.Name}";
    }
    /// <summary>A change to a runner of another machine that waits for an answer.</summary>
    public (DashboardCommand Command, string Machine)? MachineRequest { get; private set; }
    private string? machineQuestion;
    /// <param name="question">The change, such as "Restart a runner".</param>
    public void AskMachine(DashboardCommand command, string machine, string question, RunnerState runner)
    {
        // Only one question at a time, or an answer could be meant for the other.
        HistoryConfirm = false;
        MachineRequest = (command, machine);
        namesMachine = true;
        // The machine comes first, because a narrow terminal cuts the end off.
        machineQuestion = $"{question} on {machine}? [Y] Yes  [N] No: {runner.Name}";
    }
    private bool namesMachine;
    /// <summary>Whether the machine that a question is about, and the answers, can be read in full.</summary>
    internal bool QuestionFits(int width) =>
        !namesMachine || (cancelQuestion ?? machineQuestion ?? allQuestion) is not { } question || question.IndexOf("[N] No", StringComparison.Ordinal) + 7 <= width;
    public void ClearMachine() { MachineRequest = null; machineQuestion = null; }
    /// <summary>Why a runner is not in the list anymore.</summary>
    internal string? Disconnected(string? runnerId) => Machines.Find(runnerId) is ({ Snapshot: null } machine, _) ? $"{machine.Profile.Name} is not connected anymore." : null;
    public void ClearCancel() { CancelRequest = null; cancelQuestion = null; }
    /// <summary>The runners that a pending question would pause, and those that it would resume.</summary>
    public (IReadOnlyList<string> Pause, IReadOnlyList<string> Resume)? AllRequest { get; private set; }
    public void AskAll(IReadOnlyList<RunnerState> runners, string? machine = null)
    {
        RunnerState[] resume = [.. runners.Where(UserPaused)], pause = [.. runners.Where(runner => !UserPaused(runner))];
        int jobs = pause.Count(runner => runner.CurrentJob is { CompletedAt: null });
        HistoryConfirm = false;
        AllRequest = ([.. pause.Select(runner => runner.RunnerId)], [.. resume.Select(runner => runner.RunnerId)]);
        namesMachine = machine is not null;
        allQuestion = $"All runners{(machine is null ? "" : " on " + machine)}?" + (pause.Length == 0 ? "" : $" [P] Pause {pause.Length}" + (jobs == 0 ? "" : $", {Panes.Display.Count(jobs, "job")} will finish first"))
            + (resume.Length == 0 ? "" : $" [R] Resume {resume.Length}") + " [N] No";
    }
    public void ClearAll() { AllRequest = null; allQuestion = null; }
    private string? allQuestion;
    /// <summary>A runner on hold comes back by itself, so it can still be paused.</summary>
    internal static bool UserPaused(RunnerState runner) => runner.Hold is null && runner.Status is RunnerStatus.Paused or RunnerStatus.Draining;

    /// <summary>Withdraws the question when its job ends or its runner is gone, so that a late answer cannot hit something else.</summary>
    /// <returns>True when it was withdrawn just now.</returns>
    public bool SyncCancel(DashboardSnapshot snapshot)
    {
        if (MachineRequest is { } change && snapshot.Runners.All(runner => runner.RunnerId != change.Command.RunnerId))
        {
            ClearMachine();
            SetNotice(Disconnected(change.Command.RunnerId) ?? "That runner was removed.");
            return true;
        }
        if (CancelRequest is not { } request || snapshot.Runners.Any(runner => runner.RunnerId == request.RunnerId && runner.CurrentJob is { CompletedAt: null } job && job.Id == request.JobId)) return false;
        ClearCancel();
        SetNotice(Disconnected(request.RunnerId) ?? "That job has already finished.");
        return true;
    }
    /// <summary>Closes the processes when their job ends or their runner is no longer the focused one.</summary>
    /// <returns>True when they were closed just now.</returns>
    public bool SyncProcesses(DashboardSnapshot snapshot)
    {
        if (Processes.Target is not { } target) return false;
        RunnerState? runner = FocusedRunner(snapshot);
        if (runner?.RunnerId == target.RunnerId && runner.CurrentJob is { CompletedAt: null } job && job.Id == target.JobId) return false;
        Processes.Close();
        if (runner?.RunnerId == target.RunnerId) SetNotice("That job has already finished.");
        return true;
    }
    public string? VisibleNotice => cancelQuestion ?? machineQuestion ?? allQuestion ?? Notice ?? PersistentNotice;
    public void StampNotice(DateTimeOffset now) { if (noticeStarted is not null && noticeUntil is null) noticeUntil = now.AddSeconds(5); }

    public void TogglePause()
    {
        Paused = !Paused;
        logOffsets.Clear();
        Logs.SetPaused(Paused);
    }

    public void GoLive()
    {
        Paused = false;
        logOffsets.Clear();
        Logs.GoLive();
    }

    public void ToggleFilter()
    {
        WarningsOnly = !WarningsOnly;
        Logs.SetWarningsOnly(WarningsOnly);
    }

    public void SelectTab(DashboardTab tab)
    {
        HelpOpen = false;
        if (tab == Tab) return;
        HistoryConfirm = false;
        Builds.ClearConfirmation();
        // A question must not wait on a tab that is not shown.
        if (Builds.Start.Step == StartStep.Confirm) Builds.Start.Escape();
        Processes.Close();
        logOffsets[Tab] = Logs.Offset;
        Tab = tab;
        if (tab == DashboardTab.Runners) runnerSelection ??= overviewFocus;
        Logs.SetRunner(FocusedRunnerId);
        Logs.SetOffset(logOffsets.GetValueOrDefault(tab));
    }

    public void MoveTab(int delta)
    {
        int count = DashboardTabs.All.Count;
        SelectTab(DashboardTabs.All[(((int)Tab + delta) % count + count) % count].Tab);
    }

    public void ToggleHistory() => SelectTab(HistoryOpen ? DashboardTab.Overview : DashboardTab.History);

    public int RunnerIndexFor(DashboardSnapshot snapshot)
    {
        for (int index = 0; index < snapshot.Runners.Count; index++)
            if (snapshot.Runners[index].RunnerId == runnerSelection) return index;
        return Math.Clamp(runnerIndex, 0, Math.Max(0, snapshot.Runners.Count - 1));
    }

    /// <summary>
    /// The runner that was selected in the Runners tab until it disappeared, which moved the selection without the user.
    /// Until the user moves it, a key that changes a runner must not act on the new one.
    /// </summary>
    public string? LostRunner { get; private set; }
    public void AcceptSelection() => LostRunner = null;

    /// <summary>
    /// Keeps the selection on the same runner, or on its neighbor once that runner is gone.
    /// Overview shows all runners again when its focused runner is gone.
    /// </summary>
    public void SyncRunners(DashboardSnapshot snapshot)
    {
        if (overviewFocus is not null && snapshot.Runners.All(runner => runner.RunnerId != overviewFocus))
        {
            overviewFocus = null;
            logOffsets.Remove(DashboardTab.Overview);
            if (Tab != DashboardTab.Runners) Logs.SetRunner(null);
        }
        if (Tab != DashboardTab.Runners || snapshot.Runners.Count == 0) return;
        // Connections to other machines come and go.
        if (LostRunner is not null && snapshot.Runners.Any(runner => runner.RunnerId == LostRunner)) { runnerSelection = LostRunner; LostRunner = null; }
        string? before = runnerSelection;
        runnerIndex = RunnerIndexFor(snapshot);
        runnerSelection = snapshot.Runners[runnerIndex].RunnerId;
        if (before is not null && before != runnerSelection) LostRunner ??= before;
        Logs.SetRunner(runnerSelection);
    }

    public bool SelectedRunnerRemoved(DashboardSnapshot snapshot) =>
        FocusedRunnerId is not null && snapshot.Runners.All(runner => runner.RunnerId != FocusedRunnerId);

    public void MoveRunner(DashboardSnapshot snapshot, int delta)
    {
        if (snapshot.Runners.Count == 0) return;
        LostRunner = null;
        runnerIndex = Math.Clamp(RunnerIndexFor(snapshot) + delta, 0, snapshot.Runners.Count - 1);
        runnerSelection = snapshot.Runners[runnerIndex].RunnerId;
        Logs.SetRunner(runnerSelection);
    }

    /// <summary>Shows a runner's live output on the Overview tab.</summary>
    /// <returns>False when the runner is not in this dashboard.</returns>
    public bool ShowRunner(DashboardSnapshot snapshot, string runnerId)
    {
        if (snapshot.Runners.All(runner => runner.RunnerId != runnerId)) return false;
        overviewFocus = snapshot.Runners.Count == 1 ? null : runnerId;
        logOffsets.Remove(DashboardTab.Overview);
        SelectTab(DashboardTab.Overview);
        return true;
    }

    /// <summary>Shows the runner selected in the Runners tab on the Overview tab, which has the live output of this computer only.</summary>
    public void OpenRunner(DashboardSnapshot local)
    {
        DashboardSnapshot shown = Visible(local);
        if (shown.Runners.Count == 0) return;
        string id = shown.Runners[RunnerIndexFor(shown)].RunnerId;
        if (Machines.Find(id) is var (machine, _)) SetNotice($"For live output run: buildpane watch --machine {machine.Profile.Name}");
        else ShowRunner(local, id);
    }

    /// <summary>Selects the first runner of a machine in the Runners tab.</summary>
    /// <param name="machine">Null for this computer.</param>
    /// <returns>False when it has none.</returns>
    public bool ShowRunners(DashboardSnapshot local, MachineState? machine)
    {
        if ((machine is null ? local : machine.Snapshot)?.Runners is not { Count: > 0 } runners) return false;
        runnerSelection = machine is null ? runners[0].RunnerId : MachinesViewState.RunnerId(machine.Profile.Name, runners[0].RunnerId);
        LostRunner = null;
        SelectTab(DashboardTab.Runners);
        return true;
    }

    public int HistoryIndexFor(DashboardSnapshot snapshot)
    {
        if (historyAnchor is { } id)
        {
            for (int index = 0; index < snapshot.RecentRuns.Count; index++)
                if (snapshot.RecentRuns[index].Id == id) return index;
        }
        return Math.Clamp(HistoryIndex, 0, Math.Max(0, snapshot.RecentRuns.Count - 1));
    }

    public void SyncHistory(DashboardSnapshot snapshot)
    {
        if (!HistoryOpen) return;
        HistoryIndex = HistoryIndexFor(snapshot);
        if (HistorySelection is null && snapshot.RecentRuns.Count > 0) historyAnchor = snapshot.RecentRuns[HistoryIndex].Id;
    }

    public void MoveHistory(DashboardSnapshot snapshot, int delta)
    {
        if (HistorySelection is not null)
        {
            int count = HistoryDetail is null ? 0 : Panes.HistoryPane.Body(HistoryDetail).Count;
            HistoryOffset = Math.Clamp(HistoryOffset + delta, 0, Math.Max(0, count - 1));
            return;
        }
        if (snapshot.RecentRuns.Count == 0) return;
        HistoryIndex = Math.Clamp(HistoryIndexFor(snapshot) + delta, 0, snapshot.RecentRuns.Count - 1);
        ClearHistory();
        historyAnchor = snapshot.RecentRuns[HistoryIndex].Id;
    }

    public JobExecution? SelectHistory(DashboardSnapshot snapshot)
    {
        if (snapshot.RecentRuns.Count == 0) return null;
        HistoryIndex = HistoryIndexFor(snapshot);
        JobExecution selected = snapshot.RecentRuns[HistoryIndex];
        HistorySelection = selected.Id;
        historyAnchor = selected.Id;
        historyJobs[selected.Id] = selected;
        HistoryDetail = null;
        HistoryError = null;
        HistoryLoading = true;
        HistoryConfirm = false;
        HistoryOffset = 0;
        return selected;
    }

    public JobExecution? SelectedHistoryJob(DashboardSnapshot snapshot, Guid? id = null)
    {
        Guid? selection = id ?? HistorySelection;
        if (selection is null) return null;
        if (HistoryDetail?.Id == selection) return HistoryDetail;
        JobExecution? job = snapshot.RecentRuns.FirstOrDefault(job => job.Id == selection);
        return job ?? (historyJobs.TryGetValue(selection.Value, out job) ? job : null);
    }

    public void SetHistoryDetail(Guid id, JobExecution? job, string? error = null)
    {
        if (HistorySelection != id) return;
        if (job is not null && job.Id != id) { job = null; error = "History did not match this run."; }
        HistoryDetail = job;
        if (job is not null) historyJobs[id] = job;
        HistoryError = error;
        HistoryLoading = false;
    }

    public void SetHistoryConfirmation(bool value) => HistoryConfirm = value;
    public void SetHistoryAction(Guid id, string value) => historyActions[id] = value;

    public bool EscapeHistory()
    {
        if (HistoryConfirm) { HistoryConfirm = false; return true; }
        if (HistorySelection is not null) { ClearHistory(); return true; }
        if (HistoryOpen) { ToggleHistory(); return true; }
        return false;
    }

    private void ClearHistory()
    {
        JobLog.Close();
        HistorySelection = null;
        HistoryDetail = null;
        HistoryLoading = false;
        HistoryError = null;
        HistoryConfirm = false;
        HistoryOffset = 0;
    }
    public void ToggleHelp() => HelpOpen = !HelpOpen;

    public void CycleRunner(DashboardSnapshot snapshot)
    {
        if (Tab == DashboardTab.Runners)
        {
            if (snapshot.Runners.Count > 0)
                MoveRunner(snapshot, RunnerIndexFor(snapshot) + 1 == snapshot.Runners.Count ? -snapshot.Runners.Count : 1);
            return;
        }
        if (snapshot.Runners.Count <= 1)
        {
            overviewFocus = null;
            Logs.SetRunner(null);
            return;
        }

        if (overviewFocus is null)
        {
            overviewFocus = snapshot.Runners[0].RunnerId;
            Logs.SetRunner(FocusedRunnerId);
            return;
        }
        int index = -1;
        for (int i = 0; i < snapshot.Runners.Count; i++)
        {
            if (snapshot.Runners[i].RunnerId == overviewFocus)
            {
                index = i;
                break;
            }
        }

        overviewFocus = index < 0 ? snapshot.Runners[0].RunnerId
            : index + 1 == snapshot.Runners.Count ? null : snapshot.Runners[index + 1].RunnerId;
        Logs.SetRunner(FocusedRunnerId);
    }
}
