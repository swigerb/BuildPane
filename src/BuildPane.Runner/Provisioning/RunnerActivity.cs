using System.Diagnostics;
using BuildPane.Core.Models;

namespace BuildPane.Runner.Provisioning;

internal static class RunnerActivity
{
    internal static bool IsRunning(RunnerProfile profile)
    {
        string install = RunnerPaths.Resolve(profile.InstallDirectory);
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
                    if (executable is null)
                    {
                        if (Exited(process)) continue;
                        return true;
                    }
                    if (Matches(executable, install)) return true;
                }
            }
        }
        return false;
    }

    internal static bool Exited(Process process)
    {
        try { return process.HasExited || process.WaitForExit(250); }
        catch (Exception e) when (e is InvalidOperationException or NotSupportedException or System.ComponentModel.Win32Exception) { return false; }
    }

    internal static bool Matches(string executable, string installation) =>
        RunnerPaths.Contains(RunnerPaths.Resolve(installation), RunnerPaths.Resolve(executable));
}
