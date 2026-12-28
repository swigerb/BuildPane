using System.Globalization;
using System.Text.RegularExpressions;
using BuildPane.Core.Models;
using Spectre.Console;

namespace BuildPane.Cli.Dashboard.Panes;

internal static class Display
{
    public static string Duration(TimeSpan value)
    {
        if (value < TimeSpan.Zero)
        {
            value = TimeSpan.Zero;
        }
        return value.TotalHours >= 1
            ? FormattableString.Invariant($"{(int)value.TotalHours}:{value.Minutes:00}:{value.Seconds:00}")
            : FormattableString.Invariant($"{value.Minutes:00}:{value.Seconds:00}");
    }

    public static string Relative(DateTimeOffset date, DateTimeOffset now)
    {
        TimeSpan elapsed = now - date;
        return elapsed.TotalDays >= 1 ? FormattableString.Invariant($"{(int)elapsed.TotalDays}d ago")
            : elapsed.TotalHours >= 1 ? FormattableString.Invariant($"{(int)elapsed.TotalHours}h ago")
            : elapsed.TotalMinutes >= 1 ? FormattableString.Invariant($"{(int)elapsed.TotalMinutes}m ago") : "now";
    }

    public static string Number(decimal value) => value.ToString("0.##", CultureInfo.InvariantCulture);

    /// <summary>US dollars; "--" when unknown.</summary>
    public static string Dollars(decimal? value) => value switch
    {
        null => "--",
        > 0 and < 0.01m => "<$0.01",
        _ => "$" + value.Value.ToString("#,0.00", CultureInfo.InvariantCulture),
    };

    public static string Percent(double? value) => value.HasValue ? FormattableString.Invariant($"{value.Value:0}%") : "--";
    public static string ResourcePercent(double? value) => value.HasValue ? FormattableString.Invariant($"{value.Value:0.#}%") : "--";
    public static string Sha(string? value) => value is null ? "-" : value.Length > 7 ? value[..7] : value;
    public static string Bytes(long value) => value >= 1_073_741_824 ? FormattableString.Invariant($"{value / 1_073_741_824d:0.#}GiB")
        : value >= 1_048_576 ? FormattableString.Invariant($"{value / 1_048_576d:0.#}MiB")
        : value >= 1024 ? FormattableString.Invariant($"{value / 1024d:0.#}KiB") : FormattableString.Invariant($"{value}B");
    public static double? MemoryPercent(HostMetricsSnapshot host) => host.MemoryTotalBytes is > 0 && host.MemoryUsedBytes.HasValue
        ? 100d * host.MemoryUsedBytes.Value / host.MemoryTotalBytes.Value : null;
    public static string Memory(HostMetricsSnapshot host) => Percent(MemoryPercent(host));
    public static string Disk(HostMetricsSnapshot host) => host.Disks.Count > 0 && host.Disks[0].TotalBytes > 0
        ? ResourcePercent(DiskPercent(host.Disks[0])) : "--";
    public static double? DiskPercent(DiskMetrics disk) => disk.TotalBytes > 0 ? 100d * (disk.TotalBytes - disk.FreeBytes) / disk.TotalBytes : null;
    public static Color ResourceColor(double? value) => !value.HasValue ? Color.Grey : value >= 90 ? Color.Red : value >= 70 ? Color.Yellow : Color.Green;
    public static string Capacity(long bytes) => bytes >= 1_152_921_504_606_846_976 ? FormattableString.Invariant($"{bytes / 1_152_921_504_606_846_976d:0.#} EiB")
        : bytes >= 1_125_899_906_842_624 ? FormattableString.Invariant($"{bytes / 1_125_899_906_842_624d:0.#} PiB")
        : bytes >= 1_099_511_627_776 ? FormattableString.Invariant($"{bytes / 1_099_511_627_776d:0.#} TiB")
        : bytes >= 1_073_741_824 ? FormattableString.Invariant($"{bytes / 1_073_741_824d:0.#} GiB")
        : bytes >= 1_048_576 ? FormattableString.Invariant($"{bytes / 1_048_576d:0.#} MiB")
        : bytes >= 1024 ? FormattableString.Invariant($"{bytes / 1024d:0.#} KiB") : FormattableString.Invariant($"{bytes} B");
    public static string WorkSize(long? bytes) => bytes.HasValue ? Capacity(bytes.Value) : "unavailable";

    public static string? RunLink(JobExecution job)
    {
        if (job.RunId is not > 0 || job.Repository is not { } repository ||
            !Regex.IsMatch(repository, @"\A[A-Za-z0-9](?:[A-Za-z0-9-]{0,37}[A-Za-z0-9])?/[A-Za-z0-9_.-]{1,100}\z", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking))
            return null;
        string name = repository[(repository.IndexOf('/') + 1)..];
        if (name is "." or "..") return null;
        string path = $"/{repository}/actions/runs/{job.RunId.Value.ToString(CultureInfo.InvariantCulture)}";
        if (job.RunUrl is { } supplied)
        {
            if (!Uri.TryCreate(supplied, UriKind.Absolute, out Uri? uri) || uri.Scheme != Uri.UriSchemeHttps ||
                !uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase) || !uri.IsDefaultPort ||
                uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0 ||
                !uri.AbsolutePath.Equals(path, StringComparison.OrdinalIgnoreCase)) return null;
        }
        return "https://github.com" + path;
    }

    public static string Alert(JobAlertKind kind) => kind switch
    {
        JobAlertKind.Slow => "Slow",
        JobAlertKind.Stuck => "Possibly stuck",
        JobAlertKind.Waiting => "Waiting",
        JobAlertKind.NoMatchingRunner => "No matching runner",
        _ => "Alert",
    };

    /// <summary>A whole alert on one line, with what to do about it.</summary>
    public static string Alert(JobAlert alert) => Alert(alert, int.MaxValue);

    /// <summary>Shortens the reason first, because the command is what the user needs.</summary>
    public static string Alert(JobAlert alert, int width) =>
        AlertText($"{Alert(alert.Kind)}: {alert.Job}{(alert.RunnerId is null ? "" : $" on {alert.RunnerId}")}. {alert.Reason}", alert, width);

    public static string AlertText(string text, JobAlert alert, int width)
    {
        string command = $". Try: {alert.Command}";
        int room = width - PaneContent.Cells(command);
        return room < 12 ? PaneContent.Shorten(text + command, width) : PaneContent.Shorten(text, room) + command;
    }

    public static TimeSpan? JobAverage(JobExecution job, IReadOnlyList<JobExecution> history)
    {
        if (job.AverageDuration is { } average) return average;
        if (job.Repository is null || job.Workflow is null) return null;
        string key = job.JobKey ?? job.JobName;
        long[] durations = history.Where(run => run.Id != job.Id && run.CompletedAt is not null &&
                run.Result is JobResult.Succeeded or JobResult.SucceededWithIssues or JobResult.Failed &&
                string.Equals(run.Repository, job.Repository, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(run.Workflow, job.Workflow, StringComparison.Ordinal) &&
                string.Equals(run.JobKey ?? run.JobName, key, StringComparison.Ordinal))
            .Select(run => run.ElapsedAt(run.CompletedAt!.Value).Ticks).ToArray();
        return durations.Length == 0 ? null : TimeSpan.FromTicks((long)durations.Average());
    }

    public static string Status(RunnerStatus status) => status switch
    {
        RunnerStatus.Listening => "Listening",
        RunnerStatus.Busy => "Building",
        RunnerStatus.Draining => "Draining",
        RunnerStatus.Recycling => "Recycling",
        RunnerStatus.Stopped or RunnerStatus.BackingOff or RunnerStatus.NeedsRegistration or RunnerStatus.Faulted => "Offline",
        _ => status.ToString(),
    };

    public static Color StatusColor(RunnerStatus status) => status switch
    {
        RunnerStatus.Listening => Color.Green,
        RunnerStatus.Busy or RunnerStatus.Draining or RunnerStatus.BackingOff => Color.Yellow,
        RunnerStatus.Recycling => Color.Cyan1,
        RunnerStatus.Stopped or RunnerStatus.NeedsRegistration or RunnerStatus.Faulted => Color.Red,
        _ => Color.Grey,
    };

    public static string StatusIcon(RunnerStatus status) => status switch
    {
        RunnerStatus.Listening => "●",
        RunnerStatus.Busy or RunnerStatus.Draining => "⚙",
        RunnerStatus.Recycling => "↻",
        RunnerStatus.Stopped or RunnerStatus.BackingOff or RunnerStatus.NeedsRegistration or RunnerStatus.Faulted => "✖",
        RunnerStatus.Paused => "‖",
        _ => "·",
    };

    public static string Step(StepStatus status, DateTimeOffset now) => status switch
    {
        StepStatus.Running => Spinner(now),
        StepStatus.Succeeded => "✓",
        StepStatus.Failed => "✖",
        StepStatus.Canceled => "×",
        StepStatus.Skipped => "·",
        StepStatus.Unknown => "?",
        _ => "?",
    };

    public static string Build(BuildState state, DateTimeOffset now) => state switch
    {
        BuildState.Running => Spinner(now),
        BuildState.Queued => "○",
        BuildState.Waiting or BuildState.ActionRequired => "‖",
        BuildState.Succeeded => "✓",
        BuildState.Failed => "✖",
        BuildState.Canceled => "×",
        BuildState.Skipped => "·",
        _ => "?",
    };

    public static Color BuildColor(BuildState state) => state switch
    {
        BuildState.Running => Color.Cyan1,
        BuildState.Succeeded => Color.Green,
        BuildState.Failed => Color.Red,
        BuildState.Queued or BuildState.Waiting or BuildState.ActionRequired or BuildState.Canceled => Color.Yellow,
        _ => Color.Grey,
    };

    /// <summary>How long a run has taken, or null while it waits for its first runner.</summary>
    public static TimeSpan? BuildElapsed(WorkflowRun run, DateTimeOffset now) =>
        run.State is BuildState.Queued or BuildState.Waiting or BuildState.ActionRequired || run.StartedAt is not { } started ? null : (run.CompletedAt ?? now) - started;

    private static string Spinner(DateTimeOffset now)
    {
        const string frames = "⠋⠙⠹⠸⠼⠴⠦⠧⠇⠏";
        int index = (int)((now.ToUnixTimeMilliseconds() / 200 % frames.Length + frames.Length) % frames.Length);
        return frames[index].ToString();
    }

    public static Color StepColor(StepStatus status) => status switch
    {
        StepStatus.Running => Color.Cyan1,
        StepStatus.Succeeded => Color.Green,
        StepStatus.Failed => Color.Red,
        StepStatus.Canceled => Color.Yellow,
        _ => Color.Grey,
    };

    public static string Result(JobResult result) => result switch
    {
        JobResult.Succeeded or JobResult.SucceededWithIssues => "✓",
        JobResult.Failed => "✖",
        JobResult.Canceled or JobResult.Abandoned => "×",
        JobResult.Skipped => "·",
        _ => "?",
    };

    public static Color ResultColor(JobResult result) => result switch
    {
        JobResult.Succeeded or JobResult.SucceededWithIssues => Color.Green,
        JobResult.Failed => Color.Red,
        JobResult.Canceled or JobResult.Abandoned => Color.Yellow,
        _ => Color.Grey,
    };
}
