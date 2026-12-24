using BuildPane.Core.Models;

namespace BuildPane.Cli.Dashboard;

public sealed class DashboardViewState(int logBufferLines = 2000)
{
    public DashboardMode Mode { get; set; }
    public MinuteMultipliers MinuteMultipliers { get; set; } = new();
    public string? FocusedRunnerId { get; private set; }
    public bool Paused { get; private set; }
    public bool WarningsOnly { get; private set; }
    public bool HistoryOpen { get; private set; }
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

    public void ToggleHistory() => HistoryOpen = !HistoryOpen;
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
