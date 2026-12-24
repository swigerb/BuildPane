using System.Globalization;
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
    public static string Percent(double? value) => value.HasValue ? FormattableString.Invariant($"{value.Value:0}%") : "--";
    public static string ResourcePercent(double? value) => value.HasValue ? FormattableString.Invariant($"{value.Value:0.#}%") : "--";
    public static string Sha(string? value) => value is null ? "-" : value.Length > 7 ? value[..7] : value;
    public static string Bytes(long value) => value >= 1_073_741_824 ? FormattableString.Invariant($"{value / 1_073_741_824d:0.#}GiB")
        : value >= 1_048_576 ? FormattableString.Invariant($"{value / 1_048_576d:0.#}MiB")
        : value >= 1024 ? FormattableString.Invariant($"{value / 1024d:0.#}KiB") : FormattableString.Invariant($"{value}B");
    public static double? MemoryPercent(HostMetricsSnapshot host) => host.MemoryTotalBytes is > 0 && host.MemoryUsedBytes.HasValue
        ? 100d * host.MemoryUsedBytes.Value / host.MemoryTotalBytes.Value : null;
    public static string Memory(HostMetricsSnapshot host) => Percent(MemoryPercent(host));
    public static string MemoryCompact(HostMetricsSnapshot host) => host.MemoryUsedBytes is long used && host.MemoryTotalBytes is long total
        ? $"{Bytes(used)}/{Bytes(total)}" : Memory(host);
    public static string Disk(HostMetricsSnapshot host) => host.Disks.Count > 0 && host.Disks[0].TotalBytes > 0
        ? ResourcePercent(DiskPercent(host.Disks[0])) : "--";
    public static double? DiskPercent(DiskMetrics disk) => disk.TotalBytes > 0 ? 100d * (disk.TotalBytes - disk.FreeBytes) / disk.TotalBytes : null;
    public static Color ResourceColor(double? value) => !value.HasValue ? Color.Grey : value >= 90 ? Color.Red : value >= 70 ? Color.Yellow : Color.Green;
    public static string Capacity(long bytes) => bytes >= 1_073_741_824 ? FormattableString.Invariant($"{bytes / 1_073_741_824d:0.#} GiB")
        : bytes >= 1_048_576 ? FormattableString.Invariant($"{bytes / 1_048_576d:0.#} MiB")
        : bytes >= 1024 ? FormattableString.Invariant($"{bytes / 1024d:0.#} KiB") : FormattableString.Invariant($"{bytes} B");
    public static string WorkSize(long? bytes) => bytes.HasValue ? Capacity(bytes.Value) : "unavailable";

    public static string Status(RunnerStatus status) => status switch
    {
        RunnerStatus.Listening => "Listening",
        RunnerStatus.Busy or RunnerStatus.Draining => "Building",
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
