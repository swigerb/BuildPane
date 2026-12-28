using BuildPane.Core.Configuration;
using BuildPane.Core.Models;

namespace BuildPane.Tests.Core;

public sealed class JsonConfigStoreTests
{
    [Fact]
    public void Prices_that_are_not_set_follow_the_published_ones_and_impossible_ones_are_refused()
    {
        MinutePrices prices = new MinutePrices { Linux = 0 }.Effective();
        Assert.Equal(0, prices.Linux);
        Assert.Equal(MinutePrices.Published with { Linux = 0 }, prices);
        Assert.Empty(ConfigValidator.Validate(new() { Settings = new() { MinutePrices = new() { MacOS = 1000 } } }));
        Assert.Contains(ConfigValidator.Validate(new() { Settings = new() { MinutePrices = new() { MacOS = -0.01m } } }), error => error.Contains("prices", StringComparison.Ordinal));
        Assert.Contains(ConfigValidator.Validate(new() { Settings = new() { MinutePrices = null! } }), error => error.Contains("prices", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Missing_multiplier_settings_use_the_current_defaults()
    {
        string root = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        var paths = new AppPaths(root);
        paths.EnsureCreated();
        try
        {
            await File.WriteAllTextAsync(paths.ConfigFile, """{ "settings": {} }""", TestContext.Current.CancellationToken);
            Assert.Equal(new MinuteMultipliers(), (await new JsonConfigStore(paths).LoadAsync(TestContext.Current.CancellationToken)).Settings.MinuteMultipliers);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Old_config_defaults_to_enforcing_chained_hooks_and_override_round_trips()
    {
        string root = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        var paths = new AppPaths(root);
        paths.EnsureCreated();
        try
        {
            File.WriteAllText(paths.ConfigFile, """{"schemaVersion":1,"runners":[],"settings":{}}""");
            var store = new JsonConfigStore(paths);
            Assert.False((await store.LoadAsync(TestContext.Current.CancellationToken)).Hooks.IgnoreChainedHookExitCode);
            await store.UpdateAsync(value => value with { Hooks = new() { IgnoreChainedHookExitCode = true } }, TestContext.Current.CancellationToken);
            Assert.True((await store.LoadAsync(TestContext.Current.CancellationToken)).Hooks.IgnoreChainedHookExitCode);
            Assert.Contains("\"ignoreChainedHookExitCode\": true", File.ReadAllText(paths.ConfigFile));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Readers_and_writers_never_observe_partial_files()
    {
        string root = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        var paths = new AppPaths(root);
        var store = new JsonConfigStore(paths);
        try
        {
            await store.UpdateAsync(value => value with { Settings = value.Settings with { LogBufferLines = 1 } }, TestContext.Current.CancellationToken);
            Task[] readers = Enumerable.Range(0, 2).Select(_ => Task.Run(async () =>
            {
                for (int index = 0; index < 120; index++)
                {
                    BuildPaneConfig config = await store.LoadAsync(TestContext.Current.CancellationToken);
                    Assert.InRange(config.Settings.LogBufferLines, 1, 120);
                }
            }, TestContext.Current.CancellationToken)).ToArray();
            Task writer = Task.Run(async () =>
            {
                for (int index = 2; index <= 120; index++)
                {
                    int value = index;
                    await store.UpdateAsync(config => config with { Settings = config.Settings with { LogBufferLines = value } }, TestContext.Current.CancellationToken);
                }
            }, TestContext.Current.CancellationToken);
            await Task.WhenAll(readers.Append(writer));
            Assert.Equal(120, (await store.LoadAsync(TestContext.Current.CancellationToken)).Settings.LogBufferLines);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData("1", "1.67", "10.33", "2", "10")]
    [InlineData("1.5", "1.67", "10.33", "2", "10")]
    [InlineData("1", "1.67", "8", "1.67", "8")]
    [InlineData("1", "3", "10.33", "3", "10.33")]
    [InlineData("1", "1.667", "10.333", "1.667", "10.333")]
    public async Task Old_default_multipliers_are_replaced_and_chosen_ones_are_kept(string linux, string windows, string macOS, string expectedWindows, string expectedMacOS)
    {
        string root = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        var paths = new AppPaths(root);
        paths.EnsureCreated();
        try
        {
            await File.WriteAllTextAsync(paths.ConfigFile,
                $$"""{ "settings": { "minuteMultipliers": { "linux": {{linux}}, "windows": {{windows}}, "macOS": {{macOS}} } } }""", TestContext.Current.CancellationToken);
            var expected = new MinuteMultipliers
            {
                Linux = decimal.Parse(linux, System.Globalization.CultureInfo.InvariantCulture),
                Windows = decimal.Parse(expectedWindows, System.Globalization.CultureInfo.InvariantCulture),
                MacOS = decimal.Parse(expectedMacOS, System.Globalization.CultureInfo.InvariantCulture),
            };
            var store = new JsonConfigStore(paths);
            Assert.Equal(expected, (await store.LoadAsync(TestContext.Current.CancellationToken)).Settings.MinuteMultipliers);

            await store.UpdateAsync(value => value, TestContext.Current.CancellationToken);
            using var saved = System.Text.Json.JsonDocument.Parse(await File.ReadAllTextAsync(paths.ConfigFile, TestContext.Current.CancellationToken));
            var written = saved.RootElement.GetProperty("settings").GetProperty("minuteMultipliers");
            Assert.Equal(expected.Windows, written.GetProperty("windows").GetDecimal());
            Assert.Equal(expected.MacOS, written.GetProperty("macOS").GetDecimal());
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task A_paused_runner_and_notifications_survive_saving()
    {
        string root = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        var paths = new AppPaths(root);
        try
        {
            var runner = new RunnerProfile { Id = "api", Name = "API", Scope = RunnerScope.Repository, Target = "octo/api", InstallDirectory = Path.Combine(root, "api") };
            await new JsonConfigStore(paths).UpdateAsync(value => value with
            {
                Runners = [runner with { Paused = true }], Notifications = new() { OnFailure = true },
            }, TestContext.Current.CancellationToken);
            BuildPaneConfig config = await new JsonConfigStore(paths).LoadAsync(TestContext.Current.CancellationToken);
            Assert.True(Assert.Single(config.Runners).Paused);
            Assert.True(config.Notifications.OnFailure);
            Assert.False(config.Notifications.OnComplete);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Invalid_disk_json_reports_position_and_is_not_replaced()
    {
        string root = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        var paths = new AppPaths(root);
        paths.EnsureCreated();
        try
        {
            const string invalid = "{\n  \"schemaVersion\": nope\n}";
            await File.WriteAllTextAsync(paths.ConfigFile, invalid, TestContext.Current.CancellationToken);
            var store = new JsonConfigStore(paths);
            ConfigException read = await Assert.ThrowsAsync<ConfigException>(() => store.LoadAsync(TestContext.Current.CancellationToken));
            Assert.Contains("line 2", read.Message);
            Assert.Contains("position", read.Message);
            ConfigException update = await Assert.ThrowsAsync<ConfigException>(() => store.UpdateAsync(value => value, TestContext.Current.CancellationToken));
            Assert.Contains("line 2", update.Message);
            Assert.Equal(invalid, await File.ReadAllTextAsync(paths.ConfigFile, TestContext.Current.CancellationToken));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task File_lock_retries_are_bounded_and_report_the_file_in_use()
    {
        string root = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        var paths = new AppPaths(root);
        paths.EnsureCreated();
        try
        {
            await using var lease = new FileStream(paths.ConfigFile + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            var store = new JsonConfigStore(paths, TimeSpan.FromMilliseconds(100));
            ConfigException error = await Assert.ThrowsAsync<ConfigException>(() => store.UpdateAsync(value => value, TestContext.Current.CancellationToken));
            Assert.Contains("in use or inaccessible", error.Message);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Updates_are_atomic_and_invalid_input_is_never_saved()
    {
        string root = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        var paths = new AppPaths(root);
        var store = new JsonConfigStore(paths);
        try
        {
            Assert.Empty((await store.LoadAsync(TestContext.Current.CancellationToken)).Runners);
            await store.UpdateAsync(value => value with { Settings = value.Settings with { LogBufferLines = 42 } }, TestContext.Current.CancellationToken);
            Assert.Equal(42, (await store.LoadAsync(TestContext.Current.CancellationToken)).Settings.LogBufferLines);
            await Assert.ThrowsAsync<ConfigException>(() => store.UpdateAsync(value => value with { Settings = value.Settings with { LogBufferLines = 0 } }, TestContext.Current.CancellationToken));
            Assert.Equal(42, (await store.LoadAsync(TestContext.Current.CancellationToken)).Settings.LogBufferLines);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }
}
