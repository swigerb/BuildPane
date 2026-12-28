using System.Buffers.Binary;
using System.Diagnostics;
using BuildPane.Core.Abstractions;
using BuildPane.Platform.Processes;

namespace BuildPane.Tests.Platform;

public sealed class ProcessSamplerTests
{
    [Fact]
    public void Measures_this_process_and_its_parent_on_every_system()
    {
        var sampler = new ProcessSampler();
        ProcessUsage before = Assert.Single(sampler.Sample()!, process => process.Id == Environment.ProcessId);
        var burn = Stopwatch.StartNew();
        using var self = Process.GetCurrentProcess();
        TimeSpan start = self.TotalProcessorTime;
        while (self.TotalProcessorTime - start < TimeSpan.FromMilliseconds(300) && burn.Elapsed < TimeSpan.FromSeconds(20)) self.Refresh();
        IReadOnlyList<ProcessUsage> sample = sampler.Sample()!;
        ProcessUsage after = Assert.Single(sample, process => process.Id == Environment.ProcessId);
        self.Refresh();
        Assert.Equal(before.Started, after.Started);
        Assert.True(after.Cpu - before.Cpu >= TimeSpan.FromMilliseconds(200), $"{before.Cpu} to {after.Cpu}");
        // Ended children count on Linux, so only the lower side is close everywhere.
        Assert.True(after.Cpu >= self.TotalProcessorTime - TimeSpan.FromSeconds(3), $"{after.Cpu}, expected about {self.TotalProcessorTime}");
        if (!OperatingSystem.IsLinux()) Assert.True(after.Cpu <= self.TotalProcessorTime + TimeSpan.FromSeconds(1), $"{after.Cpu}, expected about {self.TotalProcessorTime}");
        Assert.True(after.ParentId > 0);
    }

    [Fact]
    public async Task Finds_a_child_process_below_this_one()
    {
        var info = OperatingSystem.IsWindows() ? new ProcessStartInfo("ping", ["-n", "30", "127.0.0.1"]) : new ProcessStartInfo("sleep", ["30"]);
        info.RedirectStandardOutput = true;
        using Process child = Process.Start(info)!;
        try { Assert.Equal(Environment.ProcessId, Assert.Single(new ProcessSampler().Sample()!, process => process.Id == child.Id).ParentId); }
        finally { child.Kill(true); await child.WaitForExitAsync(TestContext.Current.CancellationToken); }
    }

    [Fact]
    public void Linux_data_is_read_past_a_strange_name()
    {
        Assert.Equal(new ProcessUsage(7, 3, 9000, TimeSpan.FromMilliseconds(30), EndedCpu: TimeSpan.FromMilliseconds(70)),
            ProcessSampler.ParseLinux(7, "7 (a) b (c)) S 3 7 7 0 -1 4194304 1 2 3 4 1 2 3 4 20 0 1 0 9000 1"));
        var boot = new DateTimeOffset(2026, 12, 28, 0, 0, 0, TimeSpan.Zero);
        Assert.Equal(new ProcessUsage(7, 3, 9000, TimeSpan.Zero, 5L * Environment.SystemPageSize, boot.AddSeconds(90)),
            ProcessSampler.ParseLinux(7, "7 (a) S 3 7 7 0 -1 4194304 1 2 3 4 0 0 0 0 20 0 1 0 9000 1 5 18446744073709551615", boot));
        Assert.Null(ProcessSampler.ParseLinux(7, "7 (cut) S 3"));
        Assert.Null(ProcessSampler.ParseLinux(7, ""));
    }

    [Fact]
    public void Windows_records_are_followed_by_their_offsets()
    {
        var data = new byte[256];
        BinaryPrimitives.WriteInt32LittleEndian(data, 128);
        Record(data.AsSpan(), 10, 4, 111, 5, 6);
        Record(data.AsSpan(128), 11, 10, 222, 7, 0);
        Assert.Equal([new(10, 4, 111, TimeSpan.FromTicks(11), 4096, DateTimeOffset.FromFileTime(111).ToUniversalTime()), new(11, 10, 222, TimeSpan.FromTicks(7), 4096, DateTimeOffset.FromFileTime(222).ToUniversalTime())], ProcessSampler.ParseWindows(data));

        static void Record(Span<byte> data, long id, long parent, long started, long user, long kernel)
        {
            BinaryPrimitives.WriteInt64LittleEndian(data[8..], 4096);
            BinaryPrimitives.WriteInt64LittleEndian(data[32..], started);
            BinaryPrimitives.WriteInt64LittleEndian(data[40..], user);
            BinaryPrimitives.WriteInt64LittleEndian(data[48..], kernel);
            BinaryPrimitives.WriteInt64LittleEndian(data[80..], id);
            BinaryPrimitives.WriteInt64LittleEndian(data[88..], parent);
        }
    }

    [Fact]
    public void Mac_command_lines_stop_before_the_environment()
    {
        byte[] data = [2, 0, 0, 0, .. "/bin/tool\0\0\0\0tool\0two words\0SECRET=1\0"u8];
        Assert.Equal("tool two words", ProcessControl.ParseMacOsArguments(data));
        Assert.Null(ProcessControl.ParseMacOsArguments(data.AsSpan(0, 20)));
        Assert.Null(ProcessControl.ParseMacOsArguments([]));
        // An empty first argument, whose place the environment would take.
        Assert.Null(ProcessControl.ParseMacOsArguments([1, 0, 0, 0, .. "/bin/tool\0\0\0\0\0\0\0\0SECRET=1\0"u8]));
        Assert.Null(ProcessControl.ParseMacOsArguments([1, 0, 0, 0, .. "/bin/sh\0\0SECRET=1\0"u8]));
        Assert.Equal("sh", ProcessControl.ParseMacOsArguments([1, 0, 0, 0, .. "/bin/sh\0sh\0SECRET=1\0"u8]));
    }

    [Fact]
    public void Mac_times_are_converted_from_mach_units()
    {
        var info = new byte[232];
        BinaryPrimitives.WriteUInt32LittleEndian(info.AsSpan(12), 10);
        BinaryPrimitives.WriteUInt32LittleEndian(info.AsSpan(16), 4);
        BinaryPrimitives.WriteUInt64LittleEndian(info.AsSpan(120), 2);
        BinaryPrimitives.WriteUInt64LittleEndian(info.AsSpan(128), 5);
        BinaryPrimitives.WriteUInt64LittleEndian(info.AsSpan(144), 8192);
        BinaryPrimitives.WriteUInt64LittleEndian(info.AsSpan(152), 20_000_000);
        BinaryPrimitives.WriteUInt64LittleEndian(info.AsSpan(160), 4_000_000);
        Assert.Equal(new ProcessUsage(10, 4, 2_000_005, TimeSpan.FromSeconds(1), 8192, DateTimeOffset.UnixEpoch.AddMicroseconds(2_000_005)), ProcessSampler.ParseMacOs(info, 125, 3));
    }
}
