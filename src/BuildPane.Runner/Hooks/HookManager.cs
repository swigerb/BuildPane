using System.Text.Json;
using BuildPane.Core.Abstractions;
using BuildPane.Core.Models;

namespace BuildPane.Runner.Hooks;

public sealed class HookManager(IAppPaths paths, IProcessRunner processes) : IHookManager
{
    public async Task<HookStatus> InstallAsync(RunnerProfile profile, CancellationToken cancellationToken = default)
    {
        HookStatus current = await GetStatusAsync(profile, cancellationToken);
        if (current.State == HookInstallState.Installed) return current;
        if (current.State == HookInstallState.Overridden) return current;
        if (current.State == HookInstallState.Unsupported) return current;
        string directory = Path.Combine(paths.HooksDirectory, profile.Id);
        string queue = Path.Combine(paths.EventsDirectory, profile.Id);
        if (directory.Any(char.IsWhiteSpace) || directory.Contains('\'') || directory.Contains('"') || queue.Any(char.IsWhiteSpace) || queue.Contains('\'') || queue.Contains('"'))
            return new(HookInstallState.Unsupported, false, "Hook and event paths cannot contain whitespace or quotes.");
        if (OperatingSystem.IsWindows())
        {
            try
            {
                ProcessResult result = await processes.RunAsync(new("pwsh", ["-NoProfile", "-Command", "Get-ExecutionPolicy"]), TimeSpan.FromSeconds(10), cancellationToken);
                if (result.ExitCode != 0) return new(HookInstallState.Unsupported, false, "PowerShell is unavailable.");
                if (result.StandardOutput.Trim() is "Restricted" or "AllSigned") return new(HookInstallState.Unsupported, false, "PowerShell execution policy blocks hook scripts.");
            }
            catch (System.ComponentModel.Win32Exception)
            {
                try
                {
                    ProcessResult result = await processes.RunAsync(new("powershell.exe", ["-NoProfile", "-Command", "Get-ExecutionPolicy"]), TimeSpan.FromSeconds(10), cancellationToken);
                    if (result.ExitCode != 0 || result.StandardOutput.Trim() is "Restricted" or "AllSigned") return new(HookInstallState.Unsupported, false, "PowerShell execution policy blocks hook scripts.");
                }
                catch (System.ComponentModel.Win32Exception) { return new(HookInstallState.Unsupported, false, "PowerShell is unavailable."); }
            }
        }
        paths.EnsureCreated();
        Directory.CreateDirectory(directory);
        Directory.CreateDirectory(queue);
        string[] lines = RunnerEnvFile.Read(profile.InstallDirectory);
        string? started = RunnerEnvFile.Get(lines, RunnerEnvFile.Started), completed = RunnerEnvFile.Get(lines, RunnerEnvFile.Completed);
        string saved = State(profile);
        if (File.Exists(saved)) (started, completed) = ReadSaved(saved);
        else WriteSaved(saved, started, completed);
        string startScript = Path.Combine(directory, "job-started" + (OperatingSystem.IsWindows() ? ".ps1" : ".sh"));
        string endScript = Path.Combine(directory, "job-completed" + (OperatingSystem.IsWindows() ? ".ps1" : ".sh"));
        File.WriteAllText(startScript, HookScripts.Script(profile, queue, HookEventKind.JobStarted, started));
        File.WriteAllText(endScript, HookScripts.Script(profile, queue, HookEventKind.JobCompleted, completed));
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(startScript, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            File.SetUnixFileMode(endScript, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        lines = RunnerEnvFile.Replace(lines, RunnerEnvFile.Started, startScript);
        lines = RunnerEnvFile.Replace(lines, RunnerEnvFile.Completed, endScript);
        await RunnerEnvFile.WriteAsync(profile.InstallDirectory, lines, cancellationToken);
        return new(HookInstallState.Installed, started is not null || completed is not null, started is not null || completed is not null ? "Existing hooks are chained; their failures no longer block jobs." : null);
    }

    public async Task UninstallAsync(RunnerProfile profile, CancellationToken cancellationToken = default)
    {
        string saved = State(profile);
        if (File.Exists(saved))
        {
            (string? started, string? completed) = ReadSaved(saved);
            string[] lines = RunnerEnvFile.Read(profile.InstallDirectory);
            string startScript = Path.Combine(paths.HooksDirectory, profile.Id, "job-started" + (OperatingSystem.IsWindows() ? ".ps1" : ".sh"));
            string endScript = Path.Combine(paths.HooksDirectory, profile.Id, "job-completed" + (OperatingSystem.IsWindows() ? ".ps1" : ".sh"));
            if (RunnerEnvFile.Get(lines, RunnerEnvFile.Started) == startScript) lines = RunnerEnvFile.Replace(lines, RunnerEnvFile.Started, started);
            if (RunnerEnvFile.Get(lines, RunnerEnvFile.Completed) == endScript) lines = RunnerEnvFile.Replace(lines, RunnerEnvFile.Completed, completed);
            if (Directory.Exists(profile.InstallDirectory)) await RunnerEnvFile.WriteAsync(profile.InstallDirectory, lines, cancellationToken);
            File.Delete(saved);
        }
        string directory = Path.Combine(paths.HooksDirectory, profile.Id);
        if (Directory.Exists(directory)) Directory.Delete(directory, true);
    }

    public Task<HookStatus> GetStatusAsync(RunnerProfile profile, CancellationToken cancellationToken = default)
    {
        string[] lines = RunnerEnvFile.Read(profile.InstallDirectory);
        string startScript = Path.Combine(paths.HooksDirectory, profile.Id, "job-started" + (OperatingSystem.IsWindows() ? ".ps1" : ".sh"));
        string endScript = Path.Combine(paths.HooksDirectory, profile.Id, "job-completed" + (OperatingSystem.IsWindows() ? ".ps1" : ".sh"));
        string? started = RunnerEnvFile.Get(lines, RunnerEnvFile.Started), completed = RunnerEnvFile.Get(lines, RunnerEnvFile.Completed);
        string saved = State(profile);
        if (started is null && completed is null) return Task.FromResult(new HookStatus(HookInstallState.NotInstalled));
        if (started != startScript || completed != endScript)
            return Task.FromResult(new HookStatus(File.Exists(saved) ? HookInstallState.Overridden : HookInstallState.NotInstalled));
        if (!File.Exists(startScript) || !File.Exists(endScript)) return Task.FromResult(new HookStatus(HookInstallState.Damaged));
        (string? oldStart, string? oldEnd) = File.Exists(saved) ? ReadSaved(saved) : (null, null);
        bool chained = oldStart is not null || oldEnd is not null;
        string queue = Path.Combine(paths.EventsDirectory, profile.Id);
        if (File.ReadAllText(startScript) != HookScripts.Script(profile, queue, HookEventKind.JobStarted, oldStart) ||
            File.ReadAllText(endScript) != HookScripts.Script(profile, queue, HookEventKind.JobCompleted, oldEnd))
            return Task.FromResult(new HookStatus(HookInstallState.Damaged, chained));
        return Task.FromResult(new HookStatus(HookInstallState.Installed, chained, chained ? "Existing hooks are chained; their failures no longer block jobs." : null));
    }

    private string State(RunnerProfile profile) => Path.Combine(paths.StateDirectory, profile.Id + ".hooks.json");
    private static (string?, string?) ReadSaved(string path) { string[] data = JsonSerializer.Deserialize<string?[]>(File.ReadAllText(path))!; return (data[0], data[1]); }
    private static void WriteSaved(string path, string? started, string? completed) { Directory.CreateDirectory(Path.GetDirectoryName(path)!); File.WriteAllText(path, JsonSerializer.Serialize(new[] { started, completed })); }
}
