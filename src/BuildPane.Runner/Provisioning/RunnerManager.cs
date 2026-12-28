using System.Text.RegularExpressions;
using BuildPane.Core.Abstractions;
using BuildPane.Core.Models;

namespace BuildPane.Runner.Provisioning;

public sealed partial class RunnerManager(IConfigStore config, IRunnerDownloader downloader, IRunnerRegistrar registrar, IGitHubClient github, IHookManager hooks, ISupervisorLock supervisorLock, IAppPaths paths) : IRunnerManager
{
    public async Task<ProvisioningResult> AddAsync(AddRunnerRequest request, IProgress<ProvisioningProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        BuildPaneConfig current = await config.LoadAsync(cancellationToken);
        string id = Regex.Replace(request.Name.ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');
        if (id.Length == 0 || current.Runners.Any(runner => runner.Id == id)) throw new BuildPaneException("Runner names must produce a unique lowercase id.");
        string directory = request.InstallDirectory is null ? Path.Combine(current.Settings.RunnersDirectory ?? paths.RunnersDirectory, id) : Path.GetFullPath(request.InstallDirectory);
        if (directory.Any(char.IsWhiteSpace)) throw new BuildPaneException("Runner installation paths cannot contain whitespace: " + directory);
        RunnerProfile profile = new() { Id = id, Name = request.Name, Scope = request.Scope, Target = request.Target, InstallDirectory = directory, WorkDirectory = request.WorkDirectory ?? "_work", GitHubUrl = request.GitHubUrl, Labels = request.Labels, RunnerGroup = request.RunnerGroup, Ephemeral = request.Ephemeral };
        if (Directory.Exists(directory) && Directory.EnumerateFileSystemEntries(directory).Any()) throw new BuildPaneException("Runner installation directory is not empty.");
        bool extracted = false, registered = false, registrationAttempted = false, ownedWritten = false;
        string owned = Path.Combine(paths.StateDirectory, id + ".owned");
        try
        {
            progress?.Report(new(ProvisioningStage.ResolvingRelease));
            RunnerRelease release = await downloader.GetLatestReleaseAsync(cancellationToken);
            progress?.Report(new(ProvisioningStage.Downloading));
            string archive = await downloader.DownloadAsync(release, progress is null ? null : new Progress<DownloadProgress>(value => progress.Report(new(ProvisioningStage.Downloading, value))), cancellationToken);
            progress?.Report(new(ProvisioningStage.Verifying));
            progress?.Report(new(ProvisioningStage.Extracting));
            extracted = true;
            await downloader.ExtractAsync(archive, directory, cancellationToken);
            progress?.Report(new(ProvisioningStage.Registering));
            SecretValue token = request.RegistrationToken ?? await github.CreateRunnerTokenAsync(RunnerTokenKind.Registration, request.Scope, request.Target, request.GitHubUrl, cancellationToken);
            registrationAttempted = true;
            await registrar.RegisterAsync(profile, token, request.Replace, cancellationToken);
            registered = true;
            progress?.Report(new(ProvisioningStage.InstallingHooks));
            HookStatus hook = await hooks.InstallAsync(profile, cancellationToken);
            progress?.Report(new(ProvisioningStage.SavingConfiguration));
            // A running supervisor starts the runner as soon as it is saved, so saving comes last.
            if (request.InstallDirectory is null)
            {
                paths.EnsureCreated();
                File.WriteAllText(owned, directory);
                ownedWritten = true;
            }
            await config.UpdateAsync(value => value with { Runners = [.. value.Runners, profile] }, cancellationToken);
            return new(profile, release.Version, hook);
        }
        catch (Exception error)
        {
            List<string> failures = [];
            if (ownedWritten)
            {
                try { File.Delete(owned); }
                catch (Exception failure) when (failure is IOException or UnauthorizedAccessException) { failures.Add($"Could not remove '{owned}': {failure.Message}"); }
            }
            if (registered || registrationAttempted && registrar.IsRegistered(profile))
            {
                SecretValue? removalToken = null;
                try { removalToken = await github.CreateRunnerTokenAsync(RunnerTokenKind.Removal, request.Scope, request.Target, request.GitHubUrl, CancellationToken.None); }
                catch (Exception)
                {
                    failures.Add("Could not obtain a removal token; the runner may still be registered on GitHub. Remove it manually in GitHub settings.");
                }
                try { await registrar.UnregisterAsync(profile, removalToken, CancellationToken.None); }
                catch (Exception)
                {
                    failures.Add("Could not unregister the runner; it may still be registered on GitHub. Remove it manually in GitHub settings.");
                }
                if (removalToken is not null && failures.Count != 0)
                    failures.Add("Remote removal did not complete.");
            }
            if (extracted)
            {
                try { await DeleteAsync(directory); }
                catch (BuildPaneException failure)
                {
                    failures.Add(failure.Message);
                }
            }
            if (failures.Count != 0)
            {
                string message = error.Message + " " + string.Join(" ", failures);
                if (error is OperationCanceledException canceled)
                    throw new OperationCanceledException(message, canceled, canceled.CancellationToken);
                throw new BuildPaneException(message, error);
            }
            throw;
        }
    }

    public async Task RemoveAsync(string runnerId, SecretValue? removalToken, bool localOnly, StopMode mode = StopMode.Drain, Action? waiting = null, CancellationToken cancellationToken = default)
    {
        BuildPaneConfig current = await config.LoadAsync(cancellationToken);
        RunnerProfile profile = current.Runners.FirstOrDefault(runner => runner.Id == runnerId) ?? throw new BuildPaneException("Unknown runner.") { Code = ErrorCodes.NotFound };
        IDisposable? lease = supervisorLock.TryAcquireRunner(profile);
        bool requested = profile.Removing is not null, unregistered = false;
        try
        {
            if (lease is null)
            {
                if (!supervisorLock.IsHeld()) throw new BuildPaneException("The runner is running.");
                if (!supervisorLock.FollowsConfiguration())
                    throw new BuildPaneException("An older version of BuildPane is still running, and it cannot let go of a runner. Restart BuildPane, then try again.");
                // Find out that a token can't be had before stopping the runner. Waiting can outlast this one, so it isn't kept.
                if (!localOnly && removalToken is null && registrar.IsRegistered(profile))
                    await github.CreateRunnerTokenAsync(RunnerTokenKind.Removal, profile.Scope, profile.Target, profile.GitHubUrl, cancellationToken);
                requested = true;
                await config.UpdateAsync(value => WithRemoval(value, runnerId, old => old == StopMode.CancelJobs ? old : mode), cancellationToken);
                waiting?.Invoke();
                lease = await WaitForSupervisorAsync(profile, cancellationToken);
                if (lease is null) return;
            }
            await RemoveStoppedAsync(profile, removalToken, localOnly, () => unregistered = true, cancellationToken);
        }
        catch (Exception error) when (requested && !unregistered)
        {
            // The supervisor starts the runner again once the request is gone, so let go of the lease first.
            lease?.Dispose();
            lease = null;
            try { await config.UpdateAsync(value => WithRemoval(value, runnerId, _ => null), CancellationToken.None); }
            catch (Exception failure) when (failure is BuildPaneException or IOException or UnauthorizedAccessException)
            {
                string message = $"{error.Message} The runner stays stopped because the configuration could not be restored: {failure.Message}";
                if (error is OperationCanceledException canceled) throw new OperationCanceledException(message, canceled, canceled.CancellationToken);
                throw new BuildPaneException(message, error);
            }
            throw;
        }
        finally { lease?.Dispose(); }
    }

    private static BuildPaneConfig WithRemoval(BuildPaneConfig value, string runnerId, Func<StopMode?, StopMode?> change) =>
        value with { Runners = value.Runners.Select(runner => runner.Id == runnerId ? runner with { Removing = change(runner.Removing) } : runner).ToArray() };

    /// <returns>The runner's lease, or null when another command has removed the runner meanwhile.</returns>
    private async Task<IDisposable?> WaitForSupervisorAsync(RunnerProfile profile, CancellationToken cancellationToken)
    {
        while (true)
        {
            // A supervisor releases its runners before its own lock, so look at its lock first.
            bool supervised = supervisorLock.IsHeld();
            IDisposable? lease = supervisorLock.TryAcquireRunner(profile);
            try
            {
                RunnerProfile? current = (await config.LoadAsync(cancellationToken)).Runners.FirstOrDefault(runner => runner.Id == profile.Id);
                if (current is null) return null;
                if (current.Removing is null) throw new BuildPaneException("Another command called off the removal.");
                if (lease is not null)
                {
                    IDisposable acquired = lease;
                    lease = null;
                    return acquired;
                }
            }
            finally { lease?.Dispose(); }
            if (!supervised) throw new BuildPaneException("The runner is running.");
            await Task.Delay(TimeSpan.FromMilliseconds(200), cancellationToken);
        }
    }

    private async Task RemoveStoppedAsync(RunnerProfile profile, SecretValue? removalToken, bool localOnly, Action unregistered, CancellationToken cancellationToken)
    {
        string runnerId = profile.Id;
        if (registrar.IsRegistered(profile) && (!localOnly || Directory.Exists(profile.InstallDirectory)))
        {
            try
            {
                if (localOnly) await registrar.UnregisterAsync(profile, null, cancellationToken);
                else await registrar.UnregisterAsync(profile, removalToken ?? await github.CreateRunnerTokenAsync(RunnerTokenKind.Removal, profile.Scope, profile.Target, profile.GitHubUrl, cancellationToken), cancellationToken);
            }
            catch (Exception error) when (localOnly && (error is FileNotFoundException or DirectoryNotFoundException ||
                error is System.ComponentModel.Win32Exception native && native.NativeErrorCode is 2 or 3)) { }
            catch (System.ComponentModel.Win32Exception error)
            {
                throw new BuildPaneException($"Could not run the runner configuration executable for '{runnerId}'. Check that the runner files are present and accessible; use --local-only if the runner is already gone from GitHub.", error);
            }
        }
        unregistered();
        await hooks.UninstallAsync(profile, cancellationToken);
        string owned = Path.Combine(paths.StateDirectory, runnerId + ".owned");
        if (Owns(profile)) await DeleteAsync(profile.InstallDirectory);
        if (File.Exists(owned)) File.Delete(owned);
        await config.UpdateAsync(value => value with { Runners = value.Runners.Where(runner => runner.Id != runnerId).ToArray() }, cancellationToken);
    }

    public async Task<string> UpdateAsync(string runnerId, IProgress<ProvisioningProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        BuildPaneConfig current = await config.LoadAsync(cancellationToken);
        RunnerProfile profile = current.Runners.FirstOrDefault(runner => runner.Id == runnerId) ?? throw new BuildPaneException("Unknown runner.") { Code = ErrorCodes.NotFound };
        using IDisposable lease = supervisorLock.TryAcquireRunner(profile) ?? throw new BuildPaneException("The runner is running.");
        progress?.Report(new(ProvisioningStage.ResolvingRelease));
        RunnerRelease release = await downloader.GetLatestReleaseAsync(cancellationToken);
        progress?.Report(new(ProvisioningStage.Downloading));
        string archive = await downloader.DownloadAsync(release, progress is null ? null : new Progress<DownloadProgress>(value => progress.Report(new(ProvisioningStage.Downloading, value))), cancellationToken);
        string temporary = profile.InstallDirectory + "." + Guid.NewGuid().ToString("N");
        string backup = profile.InstallDirectory + ".backup-" + Guid.NewGuid().ToString("N");
        progress?.Report(new(ProvisioningStage.Verifying));
        progress?.Report(new(ProvisioningStage.Extracting));
        bool installed = false, workMoved = false, workRestored = true;
        string? workSource = null, workDestination = null;
        Exception? failure = null;
        List<string> cleanup = [];
        try
        {
            await downloader.ExtractAsync(archive, temporary, cancellationToken);
            await MoveAsync(profile.InstallDirectory, backup, cancellationToken);
            foreach (string name in new[] { ".runner", ".runner_migrated", ".credentials", ".credentials_migrated", ".credentials_rsaparams", ".env", ".path" })
            {
                string source = Path.Combine(backup, name);
                if (File.Exists(source)) File.Copy(source, Path.Combine(temporary, name), true);
            }
            HashSet<string> replaced = new(Directory.EnumerateFileSystemEntries(temporary).Select(entry => Path.GetFileName(entry)), StringComparer.OrdinalIgnoreCase);
            string originalWork = Path.GetFullPath(Path.Combine(profile.InstallDirectory, profile.WorkDirectory));
            string relative = Path.GetRelativePath(profile.InstallDirectory, originalWork);
            if (relative != "." && relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) && !Path.IsPathRooted(relative))
            {
                workSource = Path.Combine(backup, relative);
                workDestination = Path.Combine(temporary, relative);
                if (Directory.Exists(workSource))
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(workDestination)!);
                    await MoveAsync(workSource, workDestination, cancellationToken);
                    workMoved = true;
                }
            }
            // The rest of a folder that BuildPane created belongs to the runner. Any other folder can contain the user's files.
            if (!Owns(profile))
                foreach (string entry in Directory.EnumerateFileSystemEntries(backup))
                {
                    string name = Path.GetFileName(entry);
                    if (!replaced.Contains(name) && !VersionedRunnerFolder().IsMatch(name))
                        CopyMissing(entry, Path.Combine(temporary, name), cancellationToken);
                }
            await MoveAsync(temporary, profile.InstallDirectory, cancellationToken);
            installed = true;
            if (workMoved && workDestination is not null)
                workDestination = Path.Combine(profile.InstallDirectory, Path.GetRelativePath(temporary, workDestination));
            await hooks.RefreshAsync(profile, cancellationToken);
            return release.Version;
        }
        catch (Exception error)
        {
            failure = error;
            if (workMoved && workSource is not null && workDestination is not null)
            {
                try
                {
                    if (Directory.Exists(workDestination))
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(workSource)!);
                        await MoveAsync(workDestination, workSource, CancellationToken.None);
                    }
                    else throw new DirectoryNotFoundException("The moved runner work folder is missing: " + workDestination);
                }
                catch (Exception rollback) when (rollback is not OutOfMemoryException) { workRestored = false; cleanup.Add("Could not restore runner work: " + rollback.Message); }
            }
            if (installed && workRestored && Directory.Exists(backup) && Directory.Exists(profile.InstallDirectory))
            {
                try { await DeleteAsync(profile.InstallDirectory); installed = false; }
                catch (Exception rollback) when (rollback is not OutOfMemoryException) { cleanup.Add(rollback.Message); }
            }
            if (Directory.Exists(backup) && !Directory.Exists(profile.InstallDirectory))
            {
                try { await MoveAsync(backup, profile.InstallDirectory, CancellationToken.None); }
                catch (Exception rollback) when (rollback is not OutOfMemoryException) { cleanup.Add("Could not restore the previous runner: " + rollback.Message); }
            }
            throw;
        }
        finally
        {
            try { await DeleteAsync(temporary); }
            catch (Exception rollback) when (rollback is not OutOfMemoryException) { cleanup.Add(rollback.Message); }
            if (installed && failure is null)
            {
                try { await DeleteAsync(backup); }
                catch (Exception rollback) when (rollback is not OutOfMemoryException) { cleanup.Add(rollback.Message); }
            }
            if (cleanup.Count > 0) ThrowCleanup(failure, cleanup);
        }
    }

    /// <summary>Whether BuildPane created the folder. The marker names it, because an id can be used again for another folder.</summary>
    private bool Owns(RunnerProfile profile)
    {
        try { return RunnerPaths.Same(File.ReadAllText(Path.Combine(paths.StateDirectory, profile.Id + ".owned")).Trim(), profile.InstallDirectory); }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { return false; }
    }

    /// <summary>The folders that a runner keeps after updating itself, such as <c>bin.2.330.0</c>.</summary>
    [GeneratedRegex(@"^(bin|externals)\.\d+(\.\d+)+$")]
    private static partial Regex VersionedRunnerFolder();

    /// <summary>Copies what is missing in <paramref name="destination"/>, following no links.</summary>
    private static void CopyMissing(string source, string destination, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        FileAttributes attributes = File.GetAttributes(source);
        bool directory = (attributes & FileAttributes.Directory) != 0;
        if ((attributes & FileAttributes.ReparsePoint) != 0)
        {
            if (Path.Exists(destination)) return;
            FileSystemInfo link = directory ? new DirectoryInfo(source) : new FileInfo(source);
            if (link.LinkTarget is not { } target) throw new BuildPaneException($"Cannot copy the link '{source}'.");
            if (directory) Directory.CreateSymbolicLink(destination, target);
            else File.CreateSymbolicLink(destination, target);
        }
        else if (directory)
        {
            Directory.CreateDirectory(destination);
            foreach (string child in Directory.EnumerateFileSystemEntries(source)) CopyMissing(child, Path.Combine(destination, Path.GetFileName(child)), cancellationToken);
            // Last, because the folder can be read-only.
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(destination, File.GetUnixFileMode(source));
        }
        else if (!File.Exists(destination)) File.Copy(source, destination);
    }

    private static void ThrowCleanup(Exception? failure, List<string> cleanup)
    {
        if (failure is null) throw new BuildPaneException(string.Join(" ", cleanup));
        string message = failure.Message + " " + string.Join(" ", cleanup);
        if (failure is OperationCanceledException canceled) throw new OperationCanceledException(message, canceled, canceled.CancellationToken);
        throw new BuildPaneException(message, failure);
    }

    private static Task MoveAsync(string source, string destination, CancellationToken cancellationToken) =>
        WindowsFileRetry.RunAsync(() => Directory.Move(source, destination), cancellationToken);

    internal static Task DeleteEntryAsync(string path, CancellationToken cancellationToken) =>
        WindowsFileRetry.RunAsync(() => Delete(path), cancellationToken);

    internal static Task DeleteEmptyDirectoryAsync(string path, CancellationToken cancellationToken) =>
        WindowsFileRetry.RunAsync(() =>
        {
            FileAttributes attributes = File.GetAttributes(path);
            if ((attributes & FileAttributes.ReparsePoint) == 0 && (attributes & FileAttributes.ReadOnly) != 0)
                File.SetAttributes(path, FileAttributes.Normal);
            Directory.Delete(path, false);
        }, cancellationToken);

    private static async Task DeleteAsync(string directory)
    {
        try { await WindowsFileRetry.RunAsync(() => Delete(directory), CancellationToken.None); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw new BuildPaneException($"Could not remove runner folder '{directory}'. Close anything using it and retry; if it remains, remove it manually when safe.", error);
        }
    }

    private static void Delete(string path)
    {
        FileAttributes attributes;
        try { attributes = File.GetAttributes(path); }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { return; }
        if ((attributes & FileAttributes.ReparsePoint) != 0)
        {
            if (OperatingSystem.IsWindows() && (attributes & FileAttributes.Directory) != 0) Directory.Delete(path);
            else File.Delete(path);
            return;
        }
        if ((attributes & FileAttributes.Directory) != 0)
        {
            foreach (string child in Directory.EnumerateFileSystemEntries(path)) Delete(child);
            if ((attributes & FileAttributes.ReadOnly) != 0) File.SetAttributes(path, attributes & ~FileAttributes.ReadOnly);
            Directory.Delete(path);
        }
        else
        {
            if ((attributes & FileAttributes.ReadOnly) != 0) File.SetAttributes(path, attributes & ~FileAttributes.ReadOnly);
            File.Delete(path);
        }
    }
}
