using BuildPane.Core.Configuration;
using BuildPane.Core.Models;

namespace BuildPane.Tests.Core;

public sealed class JsonConfigStoreTests
{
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
