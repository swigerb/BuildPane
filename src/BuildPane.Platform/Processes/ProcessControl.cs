using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using BuildPane.Core.Abstractions;

namespace BuildPane.Platform.Processes;

public sealed class ProcessControl(IProcessSampler sampler) : IProcessControl
{
    public ProcessDescription? Describe(int id)
    {
        try
        {
            if (OperatingSystem.IsLinux())
                return new(File.ReadAllText($"/proc/{id}/comm").TrimEnd('\n'), JoinArguments(File.ReadAllBytes($"/proc/{id}/cmdline")));
            using Process process = Process.GetProcessById(id);
            string name = process.ProcessName;
            return new(name, OperatingSystem.IsWindows() ? WindowsCommandLine(process) : OperatingSystem.IsMacOS() ? MacOsCommandLine(id) : null);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or Win32Exception) { return null; }
    }

    public string? EndTree(int id, long started)
    {
        const string ended = "That process has already ended.";
        try
        {
            using Process process = Process.GetProcessById(id);
            // On Windows an open handle keeps the id from being used again between the check and the kill.
            if (OperatingSystem.IsWindows()) _ = process.SafeHandle;
            if (sampler.Sample()?.Any(usage => usage.Id == id && usage.Started == started) != true) return ended;
            process.Kill(entireProcessTree: true);
            return null;
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException) { return ended; }
        catch (AggregateException) { return "Not every process below it could be ended."; }
        catch (Win32Exception error) { return "The process could not be ended: " + error.Message; }
    }

    /// <summary>Arguments that end in a zero byte each, as Linux provides them.</summary>
    internal static string? JoinArguments(ReadOnlySpan<byte> arguments)
    {
        string text = Encoding.UTF8.GetString(arguments).TrimEnd('\0').Replace('\0', ' ');
        return text.Length == 0 ? null : text;
    }

    private static string? WindowsCommandLine(Process process)
    {
        const int commandLineInformation = 60;
        int size = 0;
        for (int attempt = 0; attempt < 3; attempt++)
        {
            nint buffer = size == 0 ? 0 : Marshal.AllocHGlobal(size);
            try
            {
                int status = NtQueryInformationProcess(process.SafeHandle, commandLineInformation, buffer, size, out int needed);
                // A UNICODE_STRING whose text follows it in the same buffer.
                if (status == 0 && buffer != 0) return Marshal.PtrToStringUni(Marshal.ReadIntPtr(buffer, nint.Size), (ushort)Marshal.ReadInt16(buffer) / 2);
                if (needed <= size) return null;
                size = needed;
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }
        return null;
    }

    private static string? MacOsCommandLine(int id)
    {
        const int kernel = 1, processArguments = 49;
        int[] name = [kernel, processArguments, id];
        nuint size = 0;
        if (Sysctl(name, 3, null, ref size, 0, 0) != 0 || size == 0) return null;
        var buffer = new byte[size];
        return Sysctl(name, 3, buffer, ref size, 0, 0) == 0 ? ParseMacOsArguments(buffer.AsSpan(0, (int)size)) : null;
    }

    /// <summary>The number of arguments, the executable's path, padding, the arguments, and then the environment, which must not be shown.</summary>
    internal static string? ParseMacOsArguments(ReadOnlySpan<byte> data)
    {
        if (data.Length < 4) return null;
        int count = BinaryPrimitives.ReadInt32LittleEndian(data);
        data = data[4..];
        int end = data.IndexOf((byte)0);
        if (count <= 0 || end < 0) return null;
        data = data[end..];
        int start = data.IndexOfAnyExcept((byte)0);
        // The path is padded to a multiple of 8 bytes. More zeros are an empty first argument, which would shift the count into the environment.
        if (start < 0 || start > (end + 8) / 8 * 8 - end) return null;
        data = data[start..];
        int length = 0;
        for (int index = 0; index < count; index++)
        {
            int next = data[length..].IndexOf((byte)0);
            if (next < 0) return null;
            length += next + 1;
        }
        return JoinArguments(data[..length]);
    }

    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(SafeHandle process, int kind, nint buffer, int length, out int needed);
    [DllImport("/usr/lib/libSystem.dylib", EntryPoint = "sysctl")]
    private static extern int Sysctl(int[] name, uint nameLength, [Out] byte[]? old, ref nuint length, nint newValue, nuint newLength);
}
