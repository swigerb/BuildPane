using System.Runtime.InteropServices;

namespace BuildPane.Platform.Metrics;

internal static class MacOsMetricsReader
{
    internal static (long Idle, long Total)? Cpu()
    {
        if (!OperatingSystem.IsMacOS()) return null;
        try
        {
            var data = new CpuStatistics();
            uint count = 4;
            if (HostStatistics(HostSelf(), 3, ref data, ref count) != 0 || count < 4) return null;
            return (data.Idle, (long)data.User + data.System + data.Idle + data.Nice);
        }
        catch (DllNotFoundException) { return null; }
        catch (EntryPointNotFoundException) { return null; }
    }

    internal static (long? Used, long? Total) Memory()
    {
        if (!OperatingSystem.IsMacOS()) return (null, null);
        try
        {
            nint total = 0;
            nuint length = (nuint)IntPtr.Size;
            if (SysctlByName("hw.memsize", ref total, ref length, 0, 0) != 0 || total <= 0) return (null, null);
            var stats = new VmStatistics();
            uint count = (uint)(Marshal.SizeOf<VmStatistics>() / sizeof(uint));
            if (HostPageSize(HostSelf(), out nuint pageSize) != 0 || pageSize == 0 ||
                HostStatistics64(HostSelf(), 4, ref stats, ref count) != 0) return (null, total);
            long available = ((long)stats.Free + stats.Inactive + stats.Purgeable + stats.Speculative) * (long)pageSize;
            return (Math.Max(0, total - available), total);
        }
        catch (DllNotFoundException) { return (null, null); }
        catch (EntryPointNotFoundException) { return (null, null); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CpuStatistics
    {
        public uint User, System, Idle, Nice;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct VmStatistics
    {
        public uint Free, Active, Inactive, Wire, ZeroFill, Reactivations, Pageins, Pageouts, Faults, Cows,
            Lookups, Hits, Purges, Purgeable, Speculative, Decompressions, Compressions, Swapins, Swapouts,
            External, Internal, TotalUncompressed, Compressed, SwapPurged, FileBacked, Anonymous, Pagesize,
            Compressor, Throttled, Swapouts64, Swapins64, Purges64, Purgeable64, Speculative64, Decompressions64,
            Compressions64, Reserved, Reserved2;
    }

    [DllImport("/usr/lib/libSystem.dylib", EntryPoint = "mach_host_self")]
    private static extern int HostSelf();
    [DllImport("/usr/lib/libSystem.dylib", EntryPoint = "host_page_size")]
    private static extern int HostPageSize(int host, out nuint size);
    [DllImport("/usr/lib/libSystem.dylib", EntryPoint = "host_statistics64")]
    private static extern int HostStatistics64(int host, int flavor, ref VmStatistics stats, ref uint count);
    [DllImport("/usr/lib/libSystem.dylib", EntryPoint = "host_statistics")]
    private static extern int HostStatistics(int host, int flavor, ref CpuStatistics data, ref uint count);
    [DllImport("/usr/lib/libSystem.dylib", EntryPoint = "sysctlbyname")]
    private static extern int SysctlByName([MarshalAs(UnmanagedType.LPUTF8Str)] string name, ref nint old, ref nuint length,
        nint newValue, nuint newLength);
}
