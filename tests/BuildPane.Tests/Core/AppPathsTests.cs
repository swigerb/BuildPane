using BuildPane.Core.Configuration;

namespace BuildPane.Tests.Core;

public sealed class AppPathsTests
{
    [Fact]
    public void Linux_runtime_fallback_is_data_run_not_run_buildpane()
    {
        string data = Path.Combine(AppContext.BaseDirectory, "data");
        Assert.Equal(Path.Combine(data, "run"), AppPaths.ResolveLinuxRuntimeDirectory(data, null));
        Assert.Equal(Path.Combine(data, "run"), AppPaths.ResolveLinuxRuntimeDirectory(data, "relative"));
        string runtime = Path.Combine(AppContext.BaseDirectory, "runtime");
        Assert.Equal(Path.Combine(runtime, "buildpane"), AppPaths.ResolveLinuxRuntimeDirectory(data, runtime));
    }

    [Fact]
    public void Home_moves_all_paths_and_does_not_create_them()
    {
        string home = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        var paths = new AppPaths(home);
        Assert.Equal(home, paths.DataDirectory);
        Assert.Equal(Path.Combine(home, "config.json"), paths.ConfigFile);
        Assert.Equal(Path.Combine(home, "runners"), paths.RunnersDirectory);
        Assert.False(Directory.Exists(home));
        try { paths.EnsureCreated(); Assert.True(Directory.Exists(paths.EventsDirectory)); }
        finally { if (Directory.Exists(home)) Directory.Delete(home, true); }
    }
}
