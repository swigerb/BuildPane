using System.Globalization;
using BuildPane.Core.Abstractions;

namespace BuildPane.Core.Models;

/// <summary>A time in which runners take no new jobs.</summary>
public sealed record QuietHours
{
    /// <summary>The days on which it begins. Empty means every day.</summary>
    public IReadOnlyList<DayOfWeek> Days { get; init; } = [];

    /// <summary>Local time as <c>HH:mm</c>.</summary>
    public string From { get; init; } = "";

    /// <summary>Local time as <c>HH:mm</c>. On the next day when it is not after <see cref="From"/>.</summary>
    public string To { get; init; } = "";

    public static bool TryTime(string? value, out TimeSpan time)
    {
        bool valid = TimeOnly.TryParseExact(value, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out TimeOnly parsed);
        time = parsed.ToTimeSpan();
        return valid;
    }
}

/// <summary>Both only matter while the machine runs on battery. Off unless asked for.</summary>
public sealed record BatterySettings
{
    /// <summary>Take no new jobs on battery power.</summary>
    public bool Pause { get; init; }

    /// <summary>Take no new jobs on battery power when less than this is left. 0 turns it off.</summary>
    public int PauseBelowPercent { get; init; }
}

/// <summary>Why runners take no new jobs although nobody paused them.</summary>
/// <param name="Until">When that ends, or null when it depends on something else than the time.</param>
/// <param name="Text">The reason and the end, for display, in the local time of the runner's machine.</param>
public sealed record RunnerHold(string Text, DateTimeOffset? Until = null);

public static class RunnerRules
{
    /// <summary>The rule that applies now, or null.</summary>
    public static RunnerHold? Hold(BuildPaneSettings settings, DateTimeOffset now, TimeZoneInfo zone, PowerState? power)
    {
        if (QuietUntil(settings.QuietHours, now, zone) is { } until)
        {
            DateTimeOffset local = TimeZoneInfo.ConvertTime(until, zone);
            bool soon = until - now < TimeSpan.FromHours(20);
            return until == DateTimeOffset.MaxValue ? new("Quiet hours all week.")
                : new("Quiet hours until " + local.ToString(soon ? "HH:mm" : "dddd HH:mm", CultureInfo.InvariantCulture) + ".", until);
        }
        if (power is not { OnBattery: true } battery) return null;
        if (settings.Battery.Pause) return new("Waiting for mains power.");
        return battery.Percent < settings.Battery.PauseBelowPercent
            ? new($"Waiting for mains power, because the battery is below {settings.Battery.PauseBelowPercent.ToString(CultureInfo.InvariantCulture)}%.") : null;
    }

    private static DateTimeOffset? QuietUntil(IReadOnlyList<QuietHours> hours, DateTimeOffset now, TimeZoneInfo zone)
    {
        if (hours.Count == 0) return null;
        DateTime today = TimeZoneInfo.ConvertTime(now, zone).Date;
        // Longer than a week, so that hours that follow each other all week are noticed.
        (DateTimeOffset Start, DateTimeOffset End)[] times = [.. Enumerable.Range(-1, 10).SelectMany(offset => hours.Select(quiet => (Day: today.AddDays(offset), Quiet: quiet)))
            .Where(item => item.Quiet.Days.Count == 0 || item.Quiet.Days.Contains(item.Day.DayOfWeek))
            .Select(item =>
            {
                QuietHours.TryTime(item.Quiet.From, out TimeSpan from);
                QuietHours.TryTime(item.Quiet.To, out TimeSpan to);
                return (Instant(item.Day + from, zone, true), Instant(item.Day.AddDays(to <= from ? 1 : 0) + to, zone, false));
            }).OrderBy(item => item.Item1)];
        DateTimeOffset end = now;
        foreach ((DateTimeOffset start, DateTimeOffset stop) in times)
            if (start <= end && stop > end) end = stop;
        return end == now ? null : end - now > TimeSpan.FromDays(7) ? DateTimeOffset.MaxValue : end;
    }

    /// <summary>When clocks go back, a time happens twice, and quiet hours cover both. A time that is skipped counts as an hour later.</summary>
    private static DateTimeOffset Instant(DateTime local, TimeZoneInfo zone, bool first)
    {
        if (zone.IsInvalidTime(local)) local = local.AddHours(1);
        TimeSpan offset = zone.IsAmbiguousTime(local) ? first ? zone.GetAmbiguousTimeOffsets(local).Max() : zone.GetAmbiguousTimeOffsets(local).Min() : zone.GetUtcOffset(local);
        return new DateTimeOffset(local, offset).ToUniversalTime();
    }
}
