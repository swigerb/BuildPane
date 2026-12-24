using System.Diagnostics;
using System.Runtime.InteropServices;
using BuildPane.Core.Abstractions;

namespace BuildPane.Runner.Processes;

internal static partial class ConsoleInterrupt
{
    private const uint FailCriticalErrors = 1;

    internal static (Process Process, StreamReader Output, StreamReader Error) Start(ProcessStartInfo info, ProcessSpec spec)
    {
        if (OperatingSystem.IsWindows())
        {
            info.CreateNewProcessGroup = true;
            info.KillOnParentExit = true;
            info.CreateNoWindow = !HasConsole();
            // Children inherit this. Without it, interrupting one that is still loading opens a modal error dialog.
            _ = SetErrorMode(GetErrorMode() | FailCriticalErrors);
        }
        else info.CreateNoWindow = true;
        var process = new Process { StartInfo = info };
        process.Start();
        process.StandardInput.Close();
        return (process, process.StandardOutput, process.StandardError);
    }

    internal static bool Interrupt(int pid)
    {
        if (!OperatingSystem.IsWindows()) return false;
        if (!HasConsole() && !AllocConsole() && Marshal.GetLastPInvokeError() != 5) return false;
        return GenerateConsoleCtrlEvent(1, (uint)pid);
    }

    private static bool HasConsole()
    {
        if (!OperatingSystem.IsWindows()) return false;
        return GetConsoleCP() != 0 || GetConsoleProcessList(out _, 1) != 0;
    }

    internal static bool Signal(int pid) => SendSignal(pid, 2) == 0;

    [LibraryImport("kernel32.dll")]
    private static partial uint GetErrorMode();

    [LibraryImport("kernel32.dll")]
    private static partial uint SetErrorMode(uint mode);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial uint GetConsoleCP();

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial uint GetConsoleProcessList(out uint process, uint count);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AllocConsole();

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GenerateConsoleCtrlEvent(uint eventType, uint processGroupId);

    [LibraryImport("libc", EntryPoint = "kill", SetLastError = true)]
    private static partial int SendSignal(int pid, int signal);
}
