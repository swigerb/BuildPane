using BuildPane.Core.Abstractions;
using BuildPane.Core.Models;

namespace BuildPane.Platform.Startup;

public static class StartupManagerFactory
{
    public static IStartupManager Create(IProcessRunner processes, IAppPaths paths, LaunchCommand launch)
    {
        if (OperatingSystem.IsWindows()) return new WindowsStartupManager(processes, paths, launch);
        if (OperatingSystem.IsMacOS()) return new MacOsStartupManager(processes, paths, launch);
        if (OperatingSystem.IsLinux()) return new LinuxStartupManager(processes, paths, launch);
        throw new PlatformNotSupportedException("BuildPane startup is supported on Windows, macOS and Linux.");
    }
}
