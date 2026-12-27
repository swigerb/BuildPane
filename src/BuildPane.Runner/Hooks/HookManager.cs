using System.Text.Json;
using BuildPane.Core.Abstractions;
using BuildPane.Core.Models;

namespace BuildPane.Runner.Hooks;

public sealed class HookManager(IAppPaths paths, IProcessRunner processes, IConfigStore? config = null, Func<string, string?>? environment = null) : IHookManager
{
    // A job inherits the hooks of the runner that runs it, which are not this runner's.
    private readonly Func<string, string?> environment = environment ??
        (name => Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true" ? null : Environment.GetEnvironmentVariable(name));

    public async Task<HookStatus> InstallAsync(RunnerProfile profile, CancellationToken cancellationToken = default)
    {
        bool ignore = await IgnoreAsync(cancellationToken);
        HookStatus current = await GetStatusAsync(profile, cancellationToken);
        if (current.State == HookInstallState.Installed) return current;
        if (current.State == HookInstallState.Overridden) return current;
        if (current.State == HookInstallState.Unsupported) return current;
        if (current.State is HookInstallState.Outdated or HookInstallState.Damaged) return await RefreshAsync(profile, cancellationToken);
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
        else
        {
            // The runner prefers .env to its environment, so the entries written below would hide hooks that are set there.
            string? inheritedStart = started is null ? Inherited(RunnerEnvFile.Started) : null;
            string? inheritedEnd = completed is null ? Inherited(RunnerEnvFile.Completed) : null;
            started ??= inheritedStart;
            completed ??= inheritedEnd;
            WriteSaved(saved, started, completed, inheritedStart is not null, inheritedEnd is not null);
        }
        string startScript = Path.Combine(directory, "job-started" + (OperatingSystem.IsWindows() ? ".ps1" : ".sh"));
        string endScript = Path.Combine(directory, "job-completed" + (OperatingSystem.IsWindows() ? ".ps1" : ".sh"));
        await WriteScriptAsync(startScript, HookScripts.Script(profile, queue, HookEventKind.JobStarted, started, ignore), cancellationToken);
        await WriteScriptAsync(endScript, HookScripts.Script(profile, queue, HookEventKind.JobCompleted, completed, ignore), cancellationToken);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(startScript, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            File.SetUnixFileMode(endScript, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        lines = RunnerEnvFile.Replace(lines, RunnerEnvFile.Started, startScript);
        lines = RunnerEnvFile.Replace(lines, RunnerEnvFile.Completed, endScript);
        await RunnerEnvFile.WriteAsync(profile.InstallDirectory, lines, cancellationToken);
        bool chained = !string.IsNullOrEmpty(started) || !string.IsNullOrEmpty(completed);
        return new(HookInstallState.Installed, chained, Policy(chained, ignore));
    }

    public async Task<HookStatus> RefreshAsync(RunnerProfile profile, CancellationToken cancellationToken = default)
    {
        HookStatus current = await GetStatusAsync(profile, cancellationToken);
        string saved = State(profile);
        if (current.State is HookInstallState.NotInstalled or HookInstallState.Unsupported or HookInstallState.Installed || !File.Exists(saved)) return current;
        (string? started, string? completed) = ReadSaved(saved);
        string queue = Path.Combine(paths.EventsDirectory, profile.Id);
        string[] lines = RunnerEnvFile.Read(profile.InstallDirectory);
        bool ignore = await IgnoreAsync(cancellationToken);
        foreach ((HookEventKind kind, string key, string? original) in new[] { (HookEventKind.JobStarted, RunnerEnvFile.Started, started), (HookEventKind.JobCompleted, RunnerEnvFile.Completed, completed) })
        {
            string script = Path.Combine(paths.HooksDirectory, profile.Id, kind == HookEventKind.JobStarted ? "job-started" : "job-completed");
            script += OperatingSystem.IsWindows() ? ".ps1" : ".sh";
            if (RunnerEnvFile.Get(lines, key) != script || !File.Exists(script)) continue;
            string contents = File.ReadAllText(script);
            if (!IsOwned(contents, profile, queue, kind, original)) continue;
            if (contents == HookScripts.Script(profile, queue, kind, original, ignore)) continue;
            await WriteScriptAsync(script, HookScripts.Script(profile, queue, kind, original, ignore), cancellationToken);
        }
        return await GetStatusAsync(profile, cancellationToken);
    }

    public async Task UninstallAsync(RunnerProfile profile, CancellationToken cancellationToken = default)
    {
        string saved = State(profile);
        string? oldStart = null, oldEnd = null;
        bool startInherited = false, endInherited = false;
        if (File.Exists(saved))
        {
            (oldStart, oldEnd) = ReadSaved(saved);
            (startInherited, endInherited) = ReadInherited(saved);
        }
        // Also without saved hooks, because .env must not keep pointing at scripts that are deleted below.
        if (Directory.Exists(profile.InstallDirectory))
        {
            string[] lines = RunnerEnvFile.Read(profile.InstallDirectory);
            string startScript = Path.Combine(paths.HooksDirectory, profile.Id, "job-started" + (OperatingSystem.IsWindows() ? ".ps1" : ".sh"));
            string endScript = Path.Combine(paths.HooksDirectory, profile.Id, "job-completed" + (OperatingSystem.IsWindows() ? ".ps1" : ".sh"));
            if (RunnerEnvFile.Get(lines, RunnerEnvFile.Started) == startScript) lines = RunnerEnvFile.Replace(lines, RunnerEnvFile.Started, startInherited ? null : oldStart);
            if (RunnerEnvFile.Get(lines, RunnerEnvFile.Completed) == endScript) lines = RunnerEnvFile.Replace(lines, RunnerEnvFile.Completed, endInherited ? null : oldEnd);
            if (!lines.SequenceEqual(RunnerEnvFile.Read(profile.InstallDirectory))) await RunnerEnvFile.WriteAsync(profile.InstallDirectory, lines, cancellationToken);
        }
        if (File.Exists(saved)) File.Delete(saved);
        string directory = Path.Combine(paths.HooksDirectory, profile.Id);
        if (Directory.Exists(directory))
        {
            string queue = Path.Combine(paths.EventsDirectory, profile.Id);
            foreach ((string name, HookEventKind kind, string? original) in new[] { ("job-started", HookEventKind.JobStarted, oldStart), ("job-completed", HookEventKind.JobCompleted, oldEnd) })
            {
                string script = Path.Combine(directory, name + (OperatingSystem.IsWindows() ? ".ps1" : ".sh"));
                if (File.Exists(script) && IsOwned(File.ReadAllText(script), profile, queue, kind, original)) File.Delete(script);
            }
            if (!Directory.EnumerateFileSystemEntries(directory).Any()) Directory.Delete(directory);
        }
    }

    public async Task<HookStatus> GetStatusAsync(RunnerProfile profile, CancellationToken cancellationToken = default)
    {
        string[] lines = RunnerEnvFile.Read(profile.InstallDirectory);
        string startScript = Path.Combine(paths.HooksDirectory, profile.Id, "job-started" + (OperatingSystem.IsWindows() ? ".ps1" : ".sh"));
        string endScript = Path.Combine(paths.HooksDirectory, profile.Id, "job-completed" + (OperatingSystem.IsWindows() ? ".ps1" : ".sh"));
        string? started = RunnerEnvFile.Get(lines, RunnerEnvFile.Started), completed = RunnerEnvFile.Get(lines, RunnerEnvFile.Completed);
        string saved = State(profile);
        if (started is null && completed is null) return new(HookInstallState.NotInstalled);
        if (started != startScript || completed != endScript)
            return new(File.Exists(saved) ? HookInstallState.Overridden : HookInstallState.NotInstalled);
        (string? oldStart, string? oldEnd) = File.Exists(saved) ? ReadSaved(saved) : (null, null);
        bool chained = !string.IsNullOrEmpty(oldStart) || !string.IsNullOrEmpty(oldEnd);
        if (!File.Exists(startScript) || !File.Exists(endScript)) return new(HookInstallState.Damaged, chained);
        string queue = Path.Combine(paths.EventsDirectory, profile.Id);
        bool ignore = await IgnoreAsync(cancellationToken);
        string start = File.ReadAllText(startScript), end = File.ReadAllText(endScript);
        if (!IsOwned(start, profile, queue, HookEventKind.JobStarted, oldStart) || !IsOwned(end, profile, queue, HookEventKind.JobCompleted, oldEnd))
            return new(HookInstallState.Damaged, chained);
        if (start != HookScripts.Script(profile, queue, HookEventKind.JobStarted, oldStart, ignore) ||
            end != HookScripts.Script(profile, queue, HookEventKind.JobCompleted, oldEnd, ignore))
            return new(HookInstallState.Outdated, chained, ("BuildPane-owned hook scripts are outdated and will be refreshed before supervision starts. " + Policy(chained, ignore)).TrimEnd());
        return new(HookInstallState.Installed, chained, Policy(chained, ignore));
    }

    private string? Inherited(string name) => environment(name) is { } value && !string.IsNullOrWhiteSpace(value) ? value : null;

    private async Task<bool> IgnoreAsync(CancellationToken cancellationToken) =>
        config is not null && (await config.LoadAsync(cancellationToken)).Hooks.IgnoreChainedHookExitCode;

    private static bool IsOwned(string contents, RunnerProfile profile, string queue, HookEventKind kind, string? original) =>
        contents == HookScripts.Script(profile, queue, kind, original, legacy: true) ||
        contents == HookScripts.Script(profile, queue, kind, original, previous: true) ||
        contents == HookScripts.Script(profile, queue, kind, original, true, previous: true) ||
        contents == HookScripts.Script(profile, queue, kind, original) ||
        contents == HookScripts.Script(profile, queue, kind, original, true);

    private static string? Policy(bool chained, bool ignore) => chained
        ? ignore ? "Existing hooks are chained; their failures are ignored (hooks.ignoreChainedHookExitCode=true)." : "Existing hooks are chained; their failures block jobs (hooks.ignoreChainedHookExitCode=false)."
        : null;

    private static async Task WriteScriptAsync(string script, string contents, CancellationToken cancellationToken)
    {
        string temporary = script + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllTextAsync(temporary, contents, cancellationToken);
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(temporary, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            await BuildPane.Runner.Provisioning.WindowsFileRetry.RunAsync(() => File.Move(temporary, script, true), cancellationToken);
        }
        finally { if (File.Exists(temporary)) await BuildPane.Runner.Provisioning.WindowsFileRetry.RunAsync(() => File.Delete(temporary), CancellationToken.None); }
    }

    private string State(RunnerProfile profile) => Path.Combine(paths.StateDirectory, profile.Id + ".hooks.json");
    private static (string?, string?) ReadSaved(string path) { string[] data = JsonSerializer.Deserialize<string?[]>(File.ReadAllText(path))!; return (data[0], data[1]); }
    private static (bool, bool) ReadInherited(string path) { string[] data = JsonSerializer.Deserialize<string?[]>(File.ReadAllText(path))!; return data.Length < 4 ? (false, false) : (data[2] is not null, data[3] is not null); }
    // The last two entries tell which hooks came from the environment and don't belong in .env. Older versions ignore them.
    private static void WriteSaved(string path, string? started, string? completed, bool startInherited, bool endInherited) { Directory.CreateDirectory(Path.GetDirectoryName(path)!); File.WriteAllText(path, JsonSerializer.Serialize(new[] { started, completed, startInherited ? "environment" : null, endInherited ? "environment" : null })); }
}
