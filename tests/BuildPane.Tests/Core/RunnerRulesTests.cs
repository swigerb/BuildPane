using BuildPane.Core.Abstractions;
using BuildPane.Core.Configuration;
using BuildPane.Core.Models;
using BuildPane.Platform.Power;

namespace BuildPane.Tests.Core;

public sealed class RunnerRulesTests
{
    private static readonly TimeZoneInfo Zone = TimeZoneInfo.CreateCustomTimeZone("test", TimeSpan.FromHours(1), "test", "test", "summer",
        [TimeZoneInfo.AdjustmentRule.CreateAdjustmentRule(DateTime.MinValue.Date, DateTime.MaxValue.Date, TimeSpan.FromHours(1),
            TimeZoneInfo.TransitionTime.CreateFixedDateRule(new(1, 1, 1, 2, 0, 0), 3, 29), TimeZoneInfo.TransitionTime.CreateFixedDateRule(new(1, 1, 1, 3, 0, 0), 10, 25))]);

    // 2026-12-28 is a Monday.
    [Theory]
    [InlineData("monday", "22:00", "06:00", "2026-12-28T21:59:59+01:00", null)]
    [InlineData("monday", "22:00", "06:00", "2026-12-28T22:00:00+01:00", "Quiet hours until 06:00.")]
    [InlineData("monday", "22:00", "06:00", "2026-12-29T05:59:59+01:00", "Quiet hours until 06:00.")]
    [InlineData("monday", "22:00", "06:00", "2026-12-29T06:00:00+01:00", null)]
    [InlineData("monday", "22:00", "06:00", "2026-12-29T22:00:00+01:00", null)]
    [InlineData("", "09:00", "17:00", "2026-12-31T08:00:00Z", "Quiet hours until 17:00.")]
    [InlineData("saturday,sunday", "00:00", "00:00", "2026-12-26T00:00:00+01:00", "Quiet hours until Monday 00:00.")]
    [InlineData("", "12:00", "12:00", "2026-12-26T00:00:00+01:00", "Quiet hours all week.")]
    // The clock goes from 02:00 to 03:00, and back from 03:00 to 02:00.
    [InlineData("", "01:00", "02:30", "2026-03-29T01:59:00+01:00", "Quiet hours until 03:30.")]
    [InlineData("", "01:00", "02:30", "2026-03-29T03:30:00+02:00", null)]
    [InlineData("", "02:15", "02:45", "2026-10-25T02:50:00+02:00", "Quiet hours until 02:45.")]
    [InlineData("", "02:15", "02:45", "2026-10-25T02:44:00+01:00", "Quiet hours until 02:45.")]
    [InlineData("", "02:15", "02:45", "2026-10-25T02:45:00+01:00", null)]
    public void Quiet_hours(string days, string from, string to, string now, string? expected)
    {
        var settings = new BuildPaneSettings { QuietHours = [new() { From = from, To = to, Days = [.. days.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(day => Enum.Parse<DayOfWeek>(day, true))] }] };
        Assert.Equal(expected, RunnerRules.Hold(settings, DateTimeOffset.Parse(now, System.Globalization.CultureInfo.InvariantCulture), Zone, null)?.Text);
    }

    [Fact]
    public void Hours_that_follow_each_other_end_together()
    {
        var settings = new BuildPaneSettings { QuietHours = [new() { From = "12:00", To = "15:00" }, new() { From = "09:00", To = "12:00" }] };
        Assert.Equal("Quiet hours until 15:00.", RunnerRules.Hold(settings, new(2026, 12, 28, 10, 0, 0, TimeSpan.FromHours(1)), Zone, null)?.Text);
    }

    [Theory]
    [InlineData(true, 0, true, 90, true)]
    [InlineData(true, 0, false, 5, false)]
    [InlineData(false, 0, true, 0, false)]
    [InlineData(false, 50, true, 49, true)]
    [InlineData(false, 50, true, 50, false)]
    [InlineData(false, 50, false, 10, false)]
    [InlineData(false, 50, true, null, false)]
    public void Battery_rules(bool pause, int below, bool onBattery, int? percent, bool expected)
    {
        var settings = new BuildPaneSettings { Battery = new() { Pause = pause, PauseBelowPercent = below } };
        Assert.Equal(expected, RunnerRules.Hold(settings, DateTimeOffset.UtcNow, Zone, new PowerState(onBattery, percent)) is not null);
        Assert.Null(RunnerRules.Hold(settings, DateTimeOffset.UtcNow, Zone, null));
    }

    [Fact]
    public async Task The_settings_are_written_as_words_and_checked()
    {
        string root = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        try
        {
            var paths = new AppPaths(root);
            Directory.CreateDirectory(root);
            await File.WriteAllTextAsync(paths.ConfigFile, """{ "settings": { "quietHours": [{ "days": ["monday", "friday"], "from": "09:00", "to": "17:00" }], "battery": { "pauseBelowPercent": 40 } } }""", TestContext.Current.CancellationToken);
            BuildPaneSettings settings = (await new JsonConfigStore(paths).LoadAsync(TestContext.Current.CancellationToken)).Settings;
            Assert.Equal([DayOfWeek.Monday, DayOfWeek.Friday], Assert.Single(settings.QuietHours).Days);
            Assert.Equal(40, settings.Battery.PauseBelowPercent);
        }
        finally { Directory.Delete(root, true); }
        Assert.Empty(ConfigValidator.Validate(new()));
        foreach (string time in new[] { "", "9:00", "25:00", "09:00:00", "x" })
            Assert.True(ConfigValidator.Validate(new() { Settings = new() { QuietHours = [new() { From = time, To = "10:00" }] } }).Count == 1, time);
        Assert.Single(ConfigValidator.Validate(new() { Settings = new() { Battery = new() { PauseBelowPercent = 101 } } }));
    }

    [Fact]
    public void Power_is_read_on_each_system()
    {
        Assert.Null(PowerReader.Windows(1, 128, 255));
        Assert.Null(PowerReader.Windows(255, 255, 255));
        Assert.Equal(new PowerState(true, 42), PowerReader.Windows(0, 1, 42));
        Assert.Equal(new PowerState(false, null), PowerReader.Windows(1, 8, 255));
        Assert.Equal(new PowerState(true, 87), PowerReader.MacOS("Now drawing from 'Battery Power'\n -InternalBattery-0 (id=1234567)\t87%; discharging; 4:32 remaining present: true\n"));
        Assert.Equal(new PowerState(false, 100), PowerReader.MacOS("Now drawing from 'AC Power'\n -InternalBattery-0 (id=1234567)\t100%; charged; 0:00 remaining present: true\n"));
        Assert.Null(PowerReader.MacOS("Now drawing from 'AC Power'\n"));

        string root = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        void Supply(string name, params (string File, string Text)[] values)
        {
            Directory.CreateDirectory(Path.Combine(root, name));
            foreach ((string file, string text) in values) File.WriteAllText(Path.Combine(root, name, file), text + "\n");
        }
        try
        {
            Assert.Null(PowerReader.Linux(root));
            Supply("mouse", ("type", "Battery"), ("scope", "Device"), ("status", "Discharging"), ("capacity", "10"));
            Supply("AC", ("type", "Mains"), ("online", "0"));
            Assert.Null(PowerReader.Linux(root));
            Supply("BAT0", ("type", "Battery"), ("status", "Discharging"), ("capacity", "61"));
            Assert.Equal(new PowerState(true, 61), PowerReader.Linux(root));
            Supply("AC", ("online", "1"));
            Assert.Equal(new PowerState(false, 61), PowerReader.Linux(root));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task This_machine_can_be_asked() =>
        Assert.True(await new PowerReader(new BuildPane.Runner.Processes.ProcessRunner()).ReadAsync(TestContext.Current.CancellationToken) is null or { Percent: null or >= 0 and <= 100 });
}
