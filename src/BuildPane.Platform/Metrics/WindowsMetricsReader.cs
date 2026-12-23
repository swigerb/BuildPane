using System.Runtime.InteropServices;
using ComTypes = System.Runtime.InteropServices.ComTypes;

namespace BuildPane.Platform.Metrics;

internal static class WindowsMetricsReader
{
    internal static (long Idle, long Total)? Cpu()
    {
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            return GetSystemTimes(out var idle, out var kernel, out var user)
                ? (Ticks(idle), Ticks(kernel) + Ticks(user)) : null;
        }
        catch (DllNotFoundException) { return null; }
        catch (EntryPointNotFoundException) { return null; }
    }

    private static long Ticks(ComTypes.FILETIME value) => ((long)value.dwHighDateTime << 32) | (uint)value.dwLowDateTime;

    internal static (long? Used, long? Total) Memory()
    {
        if (!OperatingSystem.IsWindows()) return (null, null);
        try
        {
            var status = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
            if (!GlobalMemoryStatusEx(ref status) || status.TotalPhys == 0) return (null, null);
            return ((long)(status.TotalPhys - status.AvailPhys), (long)status.TotalPhys);
        }
        catch (DllNotFoundException) { return (null, null); }
        catch (EntryPointNotFoundException) { return (null, null); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatus
    {
        public uint Length;
        public uint MemoryLoad;
        public ulong TotalPhys;
        public ulong AvailPhys;
        public ulong TotalPageFile;
        public ulong AvailPageFile;
        public ulong TotalVirtual;
        public ulong AvailVirtual;
        public ulong AvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemTimes(out ComTypes.FILETIME idle, out ComTypes.FILETIME kernel, out ComTypes.FILETIME user);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);
}
