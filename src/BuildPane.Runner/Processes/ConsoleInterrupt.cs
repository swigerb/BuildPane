using System.Diagnostics;
using System.Runtime.InteropServices;
using BuildPane.Core.Abstractions;

namespace BuildPane.Runner.Processes;

internal static partial class ConsoleInterrupt
{
    internal static (Process Process, StreamReader Output, StreamReader Error) Start(ProcessStartInfo info, ProcessSpec spec)
    {
        if (OperatingSystem.IsWindows())
        {
            info.CreateNewProcessGroup = true;
            info.KillOnParentExit = true;
        }
        info.CreateNoWindow = GetConsoleWindow() == IntPtr.Zero;
        var process = new Process { StartInfo = info };
        process.Start();
        process.StandardInput.Close();
        return (process, process.StandardOutput, process.StandardError);
    }

    internal static bool Interrupt(int pid) => GenerateConsoleCtrlEvent(1, (uint)pid);
    internal static bool Signal(int pid) => SendSignal(pid, 2) == 0;

    [LibraryImport("kernel32.dll")]
    private static partial IntPtr GetConsoleWindow();

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GenerateConsoleCtrlEvent(uint eventType, uint processGroupId);

    [LibraryImport("libc", EntryPoint = "kill", SetLastError = true)]
    private static partial int SendSignal(int pid, int signal);
}
