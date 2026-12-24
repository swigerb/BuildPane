using System.Diagnostics;
using BuildPane.Core.Models;

namespace BuildPane.Runner.Provisioning;

internal static class RunnerActivity
{
    internal static bool IsRunning(RunnerProfile profile)
    {
        string install = Path.TrimEndingDirectorySeparator(Path.GetFullPath(profile.InstallDirectory));
        foreach (string name in new[] { "Runner.Listener", "Runner.Worker" })
        {
            foreach (Process process in Process.GetProcessesByName(name))
            {
                using (process)
                {
                    string? executable = null;
                    try { executable = process.MainModule?.FileName; }
                    catch (Exception e) when (e is InvalidOperationException or NotSupportedException or System.ComponentModel.Win32Exception) { }
                    if (executable is null && OperatingSystem.IsLinux())
                    {
                        try { executable = new FileInfo($"/proc/{process.Id}/exe").ResolveLinkTarget(true)?.FullName; }
                        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
                    }
                    if (executable is null) return true;
                    string path = Path.GetFullPath(executable);
                    if (path.StartsWith(install + Path.DirectorySeparatorChar, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)) return true;
                }
            }
        }
        return false;
    }
}
