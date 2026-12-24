using BuildPane.Platform.Metrics;
using Microsoft.Extensions.Time.Testing;

namespace BuildPane.Tests.Platform;

public sealed class WorkFolderScannerTests
{
    [Fact]
    public async Task Scans_nested_and_overlapping_folders_without_double_counting_or_following_links()
    {
        string root = Path.Combine(Path.GetTempPath(), "bp-work-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            string first = Path.Combine(root, "first");
            string nested = Path.Combine(first, "nested");
            string second = Path.Combine(root, "second");
            Directory.CreateDirectory(nested);
            Directory.CreateDirectory(second);
            await File.WriteAllBytesAsync(Path.Combine(first, "a"), new byte[10], TestContext.Current.CancellationToken);
            await File.WriteAllBytesAsync(Path.Combine(nested, "b"), new byte[20], TestContext.Current.CancellationToken);
            await File.WriteAllBytesAsync(Path.Combine(second, "c"), new byte[30], TestContext.Current.CancellationToken);
            string outside = Path.Combine(root, "outside");
            Directory.CreateDirectory(outside);
            await File.WriteAllBytesAsync(Path.Combine(outside, "hidden"), new byte[500], TestContext.Current.CancellationToken);
            try
            {
                Directory.CreateSymbolicLink(Path.Combine(first, "link"), outside);
                File.CreateSymbolicLink(Path.Combine(first, "file-link"), Path.Combine(outside, "hidden"));
            }
            catch (UnauthorizedAccessException) when (OperatingSystem.IsWindows()) { }
            Assert.Equal(60, await WorkFolderScanner.MeasureAsync([first, nested, second, first], TestContext.Current.CancellationToken));
            Assert.Null(await WorkFolderScanner.MeasureAsync([Path.Combine(root, "empty-created")], TestContext.Current.CancellationToken));
            Assert.Null(await WorkFolderScanner.MeasureAsync([Path.Combine(root, "missing")], TestContext.Current.CancellationToken));
            Directory.CreateDirectory(Path.Combine(root, "empty-created"));
            Assert.Equal(0, await WorkFolderScanner.MeasureAsync([Path.Combine(root, "empty-created")], TestContext.Current.CancellationToken));
            if (Directory.Exists(Path.Combine(first, "link")))
                Assert.Null(await WorkFolderScanner.MeasureAsync([Path.Combine(first, "link")], TestContext.Current.CancellationToken));
            if (!OperatingSystem.IsWindows())
            {
                string unreadable = Path.Combine(second, "unreadable");
                Directory.CreateDirectory(unreadable);
                await File.WriteAllBytesAsync(Path.Combine(unreadable, "secret"), new byte[100], TestContext.Current.CancellationToken);
                File.SetUnixFileMode(unreadable, UnixFileMode.None);
                try { Assert.Equal(60, await WorkFolderScanner.MeasureAsync([first, nested, second], TestContext.Current.CancellationToken)); }
                finally { File.SetUnixFileMode(unreadable, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); }
            }
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Cancellation_does_not_return_a_partial_size()
    {
        string root = Path.Combine(Path.GetTempPath(), "bp-work-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            await File.WriteAllBytesAsync(Path.Combine(root, "a"), new byte[10], TestContext.Current.CancellationToken);
            using var cancellation = new CancellationTokenSource();
            await cancellation.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => WorkFolderScanner.MeasureAsync([root], cancellation.Token));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Cache_is_throttled_and_keeps_the_previous_value_until_refresh()
    {
        string root = Path.Combine(Path.GetTempPath(), "bp-work-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            string file = Path.Combine(root, "a");
            await File.WriteAllBytesAsync(file, new byte[10], TestContext.Current.CancellationToken);
            var time = new FakeTimeProvider();
            using var cache = new WorkFolderSizeCache(time);
            Assert.Null(cache.Get([root]));
            await WaitFor(() => cache.Get([root]) == 10);
            await File.WriteAllBytesAsync(file, new byte[20], TestContext.Current.CancellationToken);
            time.Advance(TimeSpan.FromSeconds(29));
            Assert.Equal(10, cache.Get([root]));
            time.Advance(TimeSpan.FromSeconds(1));
            Assert.Equal(10, cache.Get([root]));
            await WaitFor(() => cache.Get([root]) == 20);
            Assert.Null(cache.Get([Path.Combine(root, "missing")]));
            await WaitFor(() => cache.Get([Path.Combine(root, "missing")]) is null);
            string nested = Path.Combine(root, "nested");
            Directory.CreateDirectory(nested);
            await File.WriteAllBytesAsync(Path.Combine(nested, "b"), new byte[5], TestContext.Current.CancellationToken);
            time.Advance(TimeSpan.FromSeconds(30));
            await WaitFor(() => cache.Get([root, nested]) == 25);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Host_metrics_measures_each_runner_without_delaying_the_snapshot()
    {
        string root = Path.Combine(Path.GetTempPath(), "bp-work-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            string first = Path.Combine(root, "first");
            string second = Path.Combine(root, "second");
            Directory.CreateDirectory(first);
            Directory.CreateDirectory(second);
            await File.WriteAllBytesAsync(Path.Combine(first, "a"), new byte[10], TestContext.Current.CancellationToken);
            await File.WriteAllBytesAsync(Path.Combine(second, "b"), new byte[20], TestContext.Current.CancellationToken);
            var time = new FakeTimeProvider();
            using var metrics = new HostMetricsProvider(time);
            var snapshot = await metrics.SampleAsync([first, second], 0, TestContext.Current.CancellationToken);
            Assert.Equal(2, snapshot.Disks.Count);
            for (int i = 0; i < 100; i++)
            {
                snapshot = await metrics.SampleAsync([first, second], 0, TestContext.Current.CancellationToken);
                if (snapshot.Disks.All(disk => disk.WorkBytes.HasValue)) break;
                await Task.Delay(10, TestContext.Current.CancellationToken);
            }
            Assert.Equal(10, snapshot.Disks[0].WorkBytes);
            Assert.Equal(20, snapshot.Disks[1].WorkBytes);
        }
        finally { Directory.Delete(root, true); }
    }

    private static async Task WaitFor(Func<bool> condition)
    {
        for (int i = 0; i < 100 && !condition(); i++) await Task.Delay(10, TestContext.Current.CancellationToken);
        Assert.True(condition());
    }
}
