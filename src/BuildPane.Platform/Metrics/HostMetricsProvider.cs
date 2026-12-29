using BuildPane.Core.Abstractions;
using BuildPane.Core.Models;

namespace BuildPane.Platform.Metrics;

public sealed class HostMetricsProvider(TimeProvider time) : IHostMetricsProvider, IDisposable
{
    private readonly object gate = new();
    private readonly WorkFolderSizeCache work = new(time);
    private (long Idle, long Total)? previous;

    public ValueTask<HostMetricsSnapshot> SampleAsync(IReadOnlyList<string> diskPaths, long lowDiskThresholdBytes,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (gate)
        {
            var cpu = ReadCpu();
            double? percent = null;
            if (cpu is { } current)
            {
                if (previous is { } old && current.Total > old.Total && current.Idle >= old.Idle)
                {
                    long total = current.Total - old.Total;
                    percent = Math.Clamp(100d * (total - (current.Idle - old.Idle)) / total, 0, 100);
                }
                previous = current;
            }

            (long? Used, long? Total) memory = ReadMemory();
            var disks = new List<DiskMetrics>();
            foreach (string path in diskPaths.Distinct(StringComparer.Ordinal))
            {
                if (ReadDisk(path, lowDiskThresholdBytes) is { } disk)
                    disks.Add(disk);
            }
            work.Get(diskPaths);

            return ValueTask.FromResult(new HostMetricsSnapshot
            {
                SampledAt = time.GetUtcNow(), CpuPercent = percent, MemoryUsedBytes = memory.Used,
                MemoryTotalBytes = memory.Total, Disks = disks.Select(disk => disk with { WorkBytes = work.Get([disk.Path]) }).ToArray(),
            });
        }
    }

    public void SetActive(IReadOnlyList<string> diskPaths) => work.SetActive(diskPaths);

    public void Dispose() => work.Dispose();

    private static (long Idle, long Total)? ReadCpu()
    {
        if (OperatingSystem.IsWindows()) return WindowsMetricsReader.Cpu();
        if (OperatingSystem.IsLinux()) return LinuxMetricsReader.Cpu();
        if (OperatingSystem.IsMacOS()) return MacOsMetricsReader.Cpu();
        return null;
    }

    private static (long? Used, long? Total) ReadMemory()
    {
        if (OperatingSystem.IsWindows()) return WindowsMetricsReader.Memory();
        if (OperatingSystem.IsLinux()) return LinuxMetricsReader.Memory();
        if (OperatingSystem.IsMacOS()) return MacOsMetricsReader.Memory();
        return (null, null);
    }

    private static DiskMetrics? ReadDisk(string path, long threshold)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try
        {
            string full = Path.GetFullPath(path);
            var directory = new DirectoryInfo(full);
            while (directory is not null && !directory.Exists) directory = directory.Parent;
            if (directory is null) return null;
            var drive = new DriveInfo(directory.FullName);
            if (!drive.IsReady) return null;
            long available = drive.AvailableFreeSpace;
            return new DiskMetrics(path, available, drive.TotalSize, available < threshold);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or
                                  NotSupportedException or System.Security.SecurityException)
        {
            return null;
        }
    }
}
