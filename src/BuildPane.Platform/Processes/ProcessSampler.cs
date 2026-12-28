using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.InteropServices;
using BuildPane.Core.Abstractions;

namespace BuildPane.Platform.Processes;

public sealed class ProcessSampler : IProcessSampler
{
    public IReadOnlyList<ProcessUsage>? Sample()
    {
        try
        {
            if (OperatingSystem.IsWindows()) return Windows();
            if (OperatingSystem.IsLinux()) return Linux();
            if (OperatingSystem.IsMacOS()) return MacOs();
        }
        catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException or IOException or UnauthorizedAccessException) { }
        return null;
    }

    private static List<ProcessUsage> Linux()
    {
        var found = new List<ProcessUsage>();
        DateTimeOffset? boot = null;
        if (double.TryParse(File.ReadAllText("/proc/uptime").Split(' ')[0], NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out double uptime))
            boot = DateTimeOffset.UtcNow.AddSeconds(-uptime);
        foreach (string directory in Directory.EnumerateDirectories("/proc"))
        {
            if (!int.TryParse(Path.GetFileName(directory), NumberStyles.None, CultureInfo.InvariantCulture, out int id)) continue;
            // A process can end between the listing and the read.
            try { if (ParseLinux(id, File.ReadAllText(directory + "/stat"), boot) is { } usage) found.Add(usage); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
        return found;
    }

    /// <summary>Includes the time of ended children, so that work done by short-lived processes counts.</summary>
    internal static ProcessUsage? ParseLinux(int id, string stat, DateTimeOffset? boot = null)
    {
        // The name is in parentheses and can contain spaces and parentheses itself.
        int name = stat.LastIndexOf(')');
        if (name < 0) return null;
        string[] fields = stat[(name + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (fields.Length < 20 || !int.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out int parent) ||
            !long.TryParse(fields[19], NumberStyles.None, CultureInfo.InvariantCulture, out long started)) return null;
        long ticks = 0;
        for (int index = 11; index <= 14; index++)
        {
            if (!long.TryParse(fields[index], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long value)) return null;
            ticks += Math.Max(0, value);
        }
        // The kernel reports these in units of 1/100 s on every platform .NET supports.
        long pages = fields.Length > 21 && long.TryParse(fields[21], NumberStyles.None, CultureInfo.InvariantCulture, out long resident) ? resident : 0;
        return new(id, parent, started, TimeSpan.FromMilliseconds(ticks * 10), pages * Environment.SystemPageSize, boot?.AddMilliseconds(started * 10));
    }

    private static List<ProcessUsage>? Windows()
    {
        const int systemProcessInformation = 5, lengthMismatch = unchecked((int)0xC0000004);
        if (!Environment.Is64BitProcess) return null;
        int size = 1024 * 1024;
        for (int attempt = 0; attempt < 6; attempt++)
        {
            var buffer = new byte[size];
            int status = NtQuerySystemInformation(systemProcessInformation, buffer, buffer.Length, out int needed);
            if (status == 0) return ParseWindows(buffer);
            if (status != lengthMismatch) return null;
            // Processes can start between two calls, so ask for more than was needed.
            size = Math.Max(size * 2, needed + 64 * 1024);
        }
        return null;
    }

    /// <summary>Reads the 64-bit layout of SYSTEM_PROCESS_INFORMATION, one record per process.</summary>
    internal static List<ProcessUsage> ParseWindows(ReadOnlySpan<byte> data)
    {
        var found = new List<ProcessUsage>();
        while (data.Length >= 96)
        {
            long started = BinaryPrimitives.ReadInt64LittleEndian(data[32..]);
            long cpu = BinaryPrimitives.ReadInt64LittleEndian(data[40..]) + BinaryPrimitives.ReadInt64LittleEndian(data[48..]);
            found.Add(new((int)BinaryPrimitives.ReadInt64LittleEndian(data[80..]), (int)BinaryPrimitives.ReadInt64LittleEndian(data[88..]), started, TimeSpan.FromTicks(cpu),
                BinaryPrimitives.ReadInt64LittleEndian(data[8..]), started > 0 ? DateTimeOffset.FromFileTime(started).ToUniversalTime() : null));
            int next = BinaryPrimitives.ReadInt32LittleEndian(data);
            if (next <= 0 || next > data.Length) break;
            data = data[next..];
        }
        return found;
    }

    private static List<ProcessUsage>? MacOs()
    {
        const int taskAllInfo = 2, infoSize = 232;
        if (MachTimebaseInfo(out Timebase timebase) != 0 || timebase.Denominator == 0) return null;
        // Under Rosetta the timebase is that of the translated processor, but the kernel still counts in Apple silicon units.
        int translated = 0;
        nuint length = sizeof(int);
        if (SysctlByName("sysctl.proc_translated", ref translated, ref length, 0, 0) == 0 && translated == 1) timebase = new() { Numerator = 125, Denominator = 3 };
        int count = ProcListAllPids(null, 0);
        if (count <= 0) return null;
        var ids = new int[count + 64];
        count = Math.Min(ids.Length, ProcListAllPids(ids, ids.Length * sizeof(int)));
        var found = new List<ProcessUsage>();
        var info = new byte[infoSize];
        for (int index = 0; index < count; index++)
            // Processes of other users cannot be read and are left out.
            if (ProcPidInfo(ids[index], taskAllInfo, 0, info, infoSize) == infoSize)
                found.Add(ParseMacOs(info, timebase.Numerator, timebase.Denominator));
        return found;
    }

    /// <summary>Reads proc_taskallinfo. Its CPU times are in Mach time units, which are not nanoseconds on Apple silicon.</summary>
    internal static ProcessUsage ParseMacOs(ReadOnlySpan<byte> info, uint numerator, uint denominator)
    {
        ulong units = BinaryPrimitives.ReadUInt64LittleEndian(info[152..]) + BinaryPrimitives.ReadUInt64LittleEndian(info[160..]);
        long started = (long)BinaryPrimitives.ReadUInt64LittleEndian(info[120..]) * 1_000_000 + (long)BinaryPrimitives.ReadUInt64LittleEndian(info[128..]);
        return new((int)BinaryPrimitives.ReadUInt32LittleEndian(info[12..]), (int)BinaryPrimitives.ReadUInt32LittleEndian(info[16..]), started,
            TimeSpan.FromTicks((long)((double)units * numerator / denominator / 100)), BinaryPrimitives.ReadInt64LittleEndian(info[144..]), DateTimeOffset.UnixEpoch.AddMicroseconds(started));
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Timebase
    {
        public uint Numerator, Denominator;
    }

    [DllImport("ntdll.dll")]
    private static extern int NtQuerySystemInformation(int kind, [Out] byte[] buffer, int length, out int needed);
    [DllImport("/usr/lib/libSystem.dylib", EntryPoint = "mach_timebase_info")]
    private static extern int MachTimebaseInfo(out Timebase info);
    [DllImport("/usr/lib/libSystem.dylib", EntryPoint = "sysctlbyname")]
    private static extern int SysctlByName([MarshalAs(UnmanagedType.LPUTF8Str)] string name, ref int old, ref nuint length, nint newValue, nuint newLength);
    [DllImport("/usr/lib/libSystem.dylib", EntryPoint = "proc_listallpids")]
    private static extern int ProcListAllPids([Out] int[]? buffer, int size);
    [DllImport("/usr/lib/libSystem.dylib", EntryPoint = "proc_pidinfo")]
    private static extern int ProcPidInfo(int id, int flavor, ulong argument, [Out] byte[] buffer, int size);
}
