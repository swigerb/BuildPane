using BuildPane.Cli.Dashboard;
using BuildPane.Core.Abstractions;
using BuildPane.Core.Models;
using BuildPane.Runner.Supervision;

namespace BuildPane.Cli.Composition;

/// <summary>Desktop notifications of the daemon, so that a failed job is noticed without an open dashboard.</summary>
public sealed class DesktopNotifier(IDesktopNotifications desktop, IConfigStore config, LocalDashboardSource source, ISecretRedactor redactor, ILogHub log, TimeProvider time)
{
    internal static readonly TimeSpan Interval = TimeSpan.FromSeconds(2);

    /// <summary>Someone may sign in to the desktop later.</summary>
    internal static readonly TimeSpan RetryInterval = TimeSpan.FromMinutes(5);

    internal const int MaxUndelivered = 50;
    private const int MaxTitle = 100;
    private const int MaxDetail = 250;
    private NotificationSettings settings = new();
    private DateTimeOffset? checkedAt;
    private string? problem;
    private string? reported;
    private readonly Queue<JobNotice> pending = new();

    /// <summary>Runs until canceled, and then still reports jobs that ended the supervision. Never throws.</summary>
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        var notifier = new JobNotifier(source.Current, time.GetUtcNow(), settings);
        using var timer = new PeriodicTimer(Interval, time);
        try
        {
            do await PollAsync(notifier, cancellationToken);
            while (await timer.WaitForNextTickAsync(cancellationToken));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5), time);
        try { await PollAsync(notifier, limit.Token); }
        catch (OperationCanceledException) when (limit.IsCancellationRequested) { }
    }

    private async Task PollAsync(JobNotifier notifier, CancellationToken cancellationToken)
    {
        // The fleet reports a configuration that cannot be read.
        try { settings = (await config.LoadAsync(cancellationToken)).Notifications; }
        catch (Exception error) when (error is ConfigException or IOException or UnauthorizedAccessException) { }
        bool wanted = settings.OnFailure || settings.OnComplete || settings.OnAlert;
        if (wanted && (checkedAt is null || problem is not null && time.GetUtcNow() - checkedAt >= RetryInterval))
            Report(await desktop.CheckAsync(cancellationToken));
        source.DesktopNotifications = wanted && problem is null ? settings : null;

        // A notice leaves the queue only once it was dealt with, so one that a shutdown interrupts is sent by the last poll.
        foreach (JobNotice notice in notifier.Poll(source.Current, time.GetUtcNow(), settings)) pending.Enqueue(notice);
        while (pending.TryPeek(out JobNotice? notice))
        {
            if (problem is null) Report(await desktop.SendAsync(Shorten(notice.Title, MaxTitle), Shorten(notice.Detail, MaxDetail), cancellationToken));
            if (problem is not null)
            {
                // Dashboards left this one to the daemon.
                source.DesktopNotifications = null;
                source.UndeliveredNotices = [.. source.UndeliveredNotices.TakeLast(MaxUndelivered - 1), notice.Key];
            }
            pending.Dequeue();
        }
    }

    private void Report(string? result)
    {
        problem = result;
        checkedAt = time.GetUtcNow();
        if (problem is null || problem == reported) return;
        reported = problem;
        log.Publish(null, LogSource.BuildPane, LogSeverity.Warning, "Desktop notifications are unavailable: " + problem);
    }

    private string Shorten(string text, int length)
    {
        text = redactor.Redact(text);
        if (text.Length <= length) return text;
        int end = char.IsHighSurrogate(text[length - 2]) ? length - 2 : length - 1;
        return text[..end] + "…";
    }
}
