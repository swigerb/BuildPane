using BuildPane.Platform.Metrics;

namespace BuildPane.Tests.Platform;

public sealed class HostMetricsProviderTests
{
    [Fact]
    public async Task Samples_current_machine_and_handles_missing_disks()
    {
        var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider();
        var provider = new HostMetricsProvider(time);
        string disk = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"), "work");
        var first = await provider.SampleAsync([disk, disk, ""], 1, TestContext.Current.CancellationToken);
        Assert.Null(first.CpuPercent);
        Assert.Equal(time.GetUtcNow(), first.SampledAt);
        var existing = Assert.Single(first.Disks);
        Assert.Equal(disk, existing.Path);
        Assert.True(existing.TotalBytes > 0);
        Assert.True(existing.FreeBytes >= 0);
        var second = await provider.SampleAsync([], 1, TestContext.Current.CancellationToken);
        if (OperatingSystem.IsWindows() || OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
            Assert.True(second.CpuPercent is null || second.CpuPercent is >= 0 and <= 100);
        if (OperatingSystem.IsWindows() || OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
            Assert.True(second.MemoryTotalBytes is null || second.MemoryTotalBytes > 0);
        if (OperatingSystem.IsMacOS())
        {
            Assert.True(second.MemoryTotalBytes > 0);
            Assert.True(second.MemoryUsedBytes > 0 && second.MemoryUsedBytes < second.MemoryTotalBytes);
        }
    }

    [Fact]
    public void Linux_cpu_and_memory_parse_realistic_proc_data()
    {
        Assert.Equal((25L, 100L), LinuxMetricsReader.ParseCpu("cpu  10 0 20 20 5 30 5 10\ncpu0 5 0 2 3\n"));
        Assert.Null(LinuxMetricsReader.ParseCpu("cpu invalid"));
        Assert.Equal((400L * 1024, 1000L * 1024), LinuxMetricsReader.ParseMemory("MemTotal: 1000 kB\nMemAvailable: 600 kB\nMemFree: 200 kB"));
        Assert.Equal((700L * 1024, 1000L * 1024), LinuxMetricsReader.ParseMemory("MemTotal: 1000 kB\nMemFree: 200 kB\nBuffers: 20 kB\nCached: 80 kB"));
    }

    [Fact]
    public void Mac_memory_uses_real_counter_layout_and_does_not_double_count_speculative_pages()
    {
        Assert.Equal(300, MacOsMetricsReader.ParseMemory(1000, 4, 100, 50, 25));
        Assert.Equal(0, MacOsMetricsReader.ParseMemory(1000, 4, 200, 50, 25));
        Assert.Equal(1000, MacOsMetricsReader.ParseMemory(1000, 4, 0, 0, 0));
    }
}
