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
                Assert.Equal(500, await WorkFolderScanner.MeasureAsync([Path.Combine(first, "link")], TestContext.Current.CancellationToken));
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
    public async Task Dedicated_thread_survives_many_entries_and_configured_links_are_followed()
    {
        string root = Path.Combine(Path.GetTempPath(), "bp-work-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            string work = Path.Combine(root, "work");
            string nested = Path.Combine(work, "nested");
            Directory.CreateDirectory(nested);
            for (int i = 0; i < 1000; i++) File.WriteAllBytes(Path.Combine(work, i.ToString()), new byte[2]);
            File.WriteAllBytes(Path.Combine(nested, "value"), new byte[10]);
            string link = Path.Combine(root, "link");
            if (!CreateLink(link, work)) Assert.Skip("Directory links are unavailable.");
            Assert.Equal(2010, await WorkFolderScanner.MeasureAsync([work], TestContext.Current.CancellationToken));
            Assert.Equal(2010, await WorkFolderScanner.MeasureAsync([link], TestContext.Current.CancellationToken));
            Assert.Equal(10, await WorkFolderScanner.MeasureAsync([Path.Combine(link, "nested")], TestContext.Current.CancellationToken));
            string inside = Path.Combine(work, "inside-link");
            if (CreateLink(inside, nested))
                Assert.Equal(2010, await WorkFolderScanner.MeasureAsync([work], TestContext.Current.CancellationToken));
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
            cache.SetActive([root]);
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
    public async Task Between_jobs_a_folder_is_measured_after_the_job_after_cleaning_and_every_half_hour()
    {
        string root = Path.Combine(Path.GetTempPath(), "bp-work-" + Guid.NewGuid().ToString("N"));
        string checkout = Directory.CreateDirectory(Path.Combine(root, "checkout")).FullName;
        string inner = Directory.CreateDirectory(Path.Combine(checkout, "checkout")).FullName;
        try
        {
            string file = Path.Combine(checkout, "a");
            await File.WriteAllBytesAsync(file, new byte[10], TestContext.Current.CancellationToken);
            var time = new FakeTimeProvider();
            using var cache = new WorkFolderSizeCache(time);
            cache.SetActive([root]);
            await WaitFor(() => cache.Get([root]) == 10);

            await File.WriteAllBytesAsync(file, new byte[20], TestContext.Current.CancellationToken);
            cache.SetActive([]);
            time.Advance(TimeSpan.FromSeconds(30));
            await WaitFor(() => cache.Get([root]) == 20);

            // A cleaning that a locked file stopped leaves the checkout folder.
            await File.WriteAllBytesAsync(Path.Combine(inner, "b"), new byte[1], TestContext.Current.CancellationToken);
            Directory.SetLastWriteTimeUtc(inner, DateTime.UtcNow.AddSeconds(5));
            time.Advance(TimeSpan.FromSeconds(30));
            await WaitFor(() => cache.Get([root]) == 21);
            File.Delete(Path.Combine(inner, "b"));
            Directory.SetLastWriteTimeUtc(inner, DateTime.UtcNow.AddSeconds(10));
            time.Advance(TimeSpan.FromSeconds(30));
            await WaitFor(() => cache.Get([root]) == 20);

            await File.WriteAllBytesAsync(file, new byte[30], TestContext.Current.CancellationToken);
            time.Advance(TimeSpan.FromMinutes(29));
            for (int turn = 0; turn < 10; turn++)
            {
                Assert.Equal(20, cache.Get([root]));
                await Task.Delay(10, TestContext.Current.CancellationToken);
            }
            time.Advance(TimeSpan.FromMinutes(1));
            await WaitFor(() => cache.Get([root]) == 30);

            Directory.Delete(checkout, true);
            time.Advance(TimeSpan.FromSeconds(30));
            await WaitFor(() => cache.Get([root]) == 0);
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

    private static bool CreateLink(string link, string target)
    {
        try { Directory.CreateSymbolicLink(link, target); return true; }
        catch (UnauthorizedAccessException) when (OperatingSystem.IsWindows())
        {
            using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe")
            {
                UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
                ArgumentList = { "/d", "/c", "mklink", "/J", link, target },
            });
            if (process is null) return false;
            process.WaitForExit(5000);
            return process.ExitCode == 0;
        }
    }
}
