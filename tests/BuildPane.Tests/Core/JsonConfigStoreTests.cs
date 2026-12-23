using BuildPane.Core.Configuration;
using BuildPane.Core.Models;

namespace BuildPane.Tests.Core;

public sealed class JsonConfigStoreTests
{
    [Fact]
    public async Task Updates_are_atomic_and_invalid_input_is_never_saved()
    {
        string root = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        var paths = new AppPaths(root);
        var store = new JsonConfigStore(paths);
        try
        {
            Assert.Empty((await store.LoadAsync()).Runners);
            await store.UpdateAsync(value => value with { Settings = value.Settings with { LogBufferLines = 42 } });
            Assert.Equal(42, (await store.LoadAsync()).Settings.LogBufferLines);
            await Assert.ThrowsAsync<ConfigException>(() => store.UpdateAsync(value => value with { Settings = value.Settings with { LogBufferLines = 0 } }));
            Assert.Equal(42, (await store.LoadAsync()).Settings.LogBufferLines);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }
}
