using BuildPane.Core.Models;

namespace BuildPane.Cli.Dashboard;

public sealed class DashboardViewState(int logBufferLines = 2000)
{
    public DashboardMode Mode { get; set; }
    public string? FocusedRunnerId { get; private set; }
    public bool Paused { get; private set; }
    public bool WarningsOnly { get; private set; }
    public bool HistoryOpen { get; private set; }
    public int HistoryIndex { get; private set; }
    public Guid? HistorySelection { get; private set; }
    public JobExecution? HistoryDetail { get; private set; }
    public bool HistoryLoading { get; private set; }
    public string? HistoryError { get; private set; }
    public bool HistoryConfirm { get; private set; }
    public int HistoryOffset { get; private set; }
    public string? HistoryAction { get; private set; }
    public bool HelpOpen { get; private set; }
    public string? Notice { get; private set; }
    public string? PersistentNotice { get; private set; }
    private DateTimeOffset? noticeUntil;
    private DateTimeOffset? noticeStarted;
    public void ExpireNotice(DateTimeOffset now) { if (noticeUntil is not null && now >= noticeUntil) { Notice = null; noticeUntil = null; } }
    public LogBuffer Logs { get; } = new(logBufferLines);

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
    public string? VisibleNotice => Notice ?? PersistentNotice;
    public void StampNotice(DateTimeOffset now) { if (noticeStarted is not null && noticeUntil is null) noticeUntil = now.AddSeconds(5); }

    public void TogglePause()
    {
        Paused = !Paused;
        Logs.SetPaused(Paused);
    }

    public void GoLive()
    {
        Paused = false;
        Logs.GoLive();
    }

    public void ToggleFilter()
    {
        WarningsOnly = !WarningsOnly;
        Logs.SetWarningsOnly(WarningsOnly);
    }

    public void ToggleHistory()
    {
        HistoryOpen = !HistoryOpen;
        if (HistoryOpen) HistoryIndex = 0;
        else ClearHistory();
    }

    public void MoveHistory(DashboardSnapshot snapshot, int delta)
    {
        if (HistorySelection is not null)
        {
            int count = HistoryDetail?.LogExcerpt?.Split('\n').Length ?? 0;
            HistoryOffset = Math.Clamp(HistoryOffset + delta, 0, Math.Max(0, count - 1));
            return;
        }
        if (snapshot.RecentRuns.Count == 0) return;
        HistoryIndex = Math.Clamp(HistoryIndex + delta, 0, snapshot.RecentRuns.Count - 1);
        ClearHistory();
    }

    public JobExecution? SelectHistory(DashboardSnapshot snapshot)
    {
        if (snapshot.RecentRuns.Count == 0) return null;
        HistoryIndex = Math.Clamp(HistoryIndex, 0, snapshot.RecentRuns.Count - 1);
        JobExecution selected = snapshot.RecentRuns[HistoryIndex];
        HistorySelection = selected.Id;
        HistoryDetail = null;
        HistoryError = null;
        HistoryLoading = true;
        HistoryConfirm = false;
        HistoryOffset = 0;
        return selected;
    }

    public void SetHistoryDetail(Guid id, JobExecution? job, string? error = null)
    {
        if (HistorySelection != id) return;
        HistoryDetail = job;
        HistoryError = error;
        HistoryLoading = false;
    }

    public void SetHistoryConfirmation(bool value) => HistoryConfirm = value;
    public void SetHistoryAction(string? value) => HistoryAction = value;

    public bool EscapeHistory()
    {
        if (HistoryConfirm) { HistoryConfirm = false; return true; }
        if (HistorySelection is not null) { ClearHistory(); return true; }
        if (HistoryOpen) { ToggleHistory(); return true; }
        return false;
    }

    private void ClearHistory()
    {
        HistorySelection = null;
        HistoryDetail = null;
        HistoryLoading = false;
        HistoryError = null;
        HistoryConfirm = false;
        HistoryOffset = 0;
        HistoryAction = null;
    }
    public void ToggleHelp() => HelpOpen = !HelpOpen;

    public void CycleRunner(DashboardSnapshot snapshot)
    {
        if (snapshot.Runners.Count <= 1)
        {
            FocusedRunnerId = null;
            Logs.SetRunner(null);
            return;
        }

        if (FocusedRunnerId is null)
        {
            FocusedRunnerId = snapshot.Runners[0].RunnerId;
            Logs.SetRunner(FocusedRunnerId);
            return;
        }
        int index = -1;
        for (int i = 0; i < snapshot.Runners.Count; i++)
        {
            if (snapshot.Runners[i].RunnerId == FocusedRunnerId)
            {
                index = i;
                break;
            }
        }

        FocusedRunnerId = index < 0 ? snapshot.Runners[0].RunnerId
            : index + 1 == snapshot.Runners.Count ? null : snapshot.Runners[index + 1].RunnerId;
        Logs.SetRunner(FocusedRunnerId);
    }
}
