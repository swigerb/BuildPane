using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace BuildPane.Tests;

internal static class ModuleInitializer
{
    [ModuleInitializer]
    internal static void Initialize()
    {
        if (OperatingSystem.IsWindows()) _ = SetErrorMode(GetErrorMode() | 0x0001 | 0x0002);
    }

    [DllImport("kernel32.dll")] private static extern uint GetErrorMode();
    [DllImport("kernel32.dll")] private static extern uint SetErrorMode(uint mode);
}
