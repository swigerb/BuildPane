using System.Text.RegularExpressions;
using BuildPane.Core.Abstractions;
using BuildPane.Core.Models;

namespace BuildPane.Runner.Provisioning;

public sealed class RunnerManager(IConfigStore config, IRunnerDownloader downloader, IRunnerRegistrar registrar, IGitHubClient github, IHookManager hooks, ISupervisorLock supervisorLock, IAppPaths paths) : IRunnerManager
{
    public async Task<ProvisioningResult> AddAsync(AddRunnerRequest request, IProgress<ProvisioningProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        BuildPaneConfig current = await config.LoadAsync(cancellationToken);
        string id = Regex.Replace(request.Name.ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');
        if (id.Length == 0 || current.Runners.Any(runner => runner.Id == id)) throw new BuildPaneException("Runner names must produce a unique lowercase id.");
        string directory = request.InstallDirectory ?? Path.Combine(current.Settings.RunnersDirectory ?? paths.RunnersDirectory, id);
        RunnerProfile profile = new() { Id = id, Name = request.Name, Scope = request.Scope, Target = request.Target, InstallDirectory = directory, WorkDirectory = request.WorkDirectory ?? "_work", GitHubUrl = request.GitHubUrl, Labels = request.Labels, RunnerGroup = request.RunnerGroup, Ephemeral = request.Ephemeral };
        if (Directory.Exists(directory) && Directory.EnumerateFileSystemEntries(directory).Any()) throw new BuildPaneException("Runner installation directory is not empty.");
        bool extracted = false, registered = false;
        try
        {
            progress?.Report(new(ProvisioningStage.ResolvingRelease));
            RunnerRelease release = await downloader.GetLatestReleaseAsync(cancellationToken);
            progress?.Report(new(ProvisioningStage.Downloading));
            string archive = await downloader.DownloadAsync(release, progress is null ? null : new Progress<DownloadProgress>(value => progress.Report(new(ProvisioningStage.Downloading, value))), cancellationToken);
            progress?.Report(new(ProvisioningStage.Extracting));
            await downloader.ExtractAsync(archive, directory, cancellationToken);
            extracted = true;
            progress?.Report(new(ProvisioningStage.Registering));
            SecretValue token = request.RegistrationToken ?? await github.CreateRunnerTokenAsync(RunnerTokenKind.Registration, request.Scope, request.Target, request.GitHubUrl, cancellationToken);
            await registrar.RegisterAsync(profile, token, request.Replace, cancellationToken);
            registered = true;
            progress?.Report(new(ProvisioningStage.InstallingHooks));
            HookStatus hook = await hooks.InstallAsync(profile, cancellationToken);
            progress?.Report(new(ProvisioningStage.SavingConfiguration));
            await config.UpdateAsync(value => value with { Runners = [.. value.Runners, profile] }, cancellationToken);
            if (request.InstallDirectory is null) File.WriteAllText(Path.Combine(paths.StateDirectory, id + ".owned"), directory);
            return new(profile, release.Version, hook);
        }
        catch
        {
            if (registered) await registrar.UnregisterAsync(profile, null, cancellationToken);
            if (extracted && Directory.Exists(directory)) Directory.Delete(directory, true);
            throw;
        }
    }

    public async Task RemoveAsync(string runnerId, SecretValue? removalToken, bool localOnly, CancellationToken cancellationToken = default)
    {
        BuildPaneConfig current = await config.LoadAsync(cancellationToken);
        RunnerProfile profile = current.Runners.FirstOrDefault(runner => runner.Id == runnerId) ?? throw new BuildPaneException("Unknown runner.");
        using IDisposable lease = supervisorLock.TryAcquireRunner(profile) ?? throw new BuildPaneException("The runner is running.");
        await hooks.UninstallAsync(profile, cancellationToken);
        if (localOnly) await registrar.UnregisterAsync(profile, null, cancellationToken);
        else await registrar.UnregisterAsync(profile, removalToken ?? await github.CreateRunnerTokenAsync(RunnerTokenKind.Removal, profile.Scope, profile.Target, profile.GitHubUrl, cancellationToken), cancellationToken);
        if (Directory.Exists(profile.InstallDirectory) && File.Exists(Path.Combine(paths.StateDirectory, runnerId + ".owned"))) Directory.Delete(profile.InstallDirectory, true);
        if (File.Exists(Path.Combine(paths.StateDirectory, runnerId + ".owned"))) File.Delete(Path.Combine(paths.StateDirectory, runnerId + ".owned"));
        await config.UpdateAsync(value => value with { Runners = value.Runners.Where(runner => runner.Id != runnerId).ToArray() }, cancellationToken);
    }

    public async Task<string> UpdateAsync(string runnerId, IProgress<ProvisioningProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        BuildPaneConfig current = await config.LoadAsync(cancellationToken);
        RunnerProfile profile = current.Runners.FirstOrDefault(runner => runner.Id == runnerId) ?? throw new BuildPaneException("Unknown runner.");
        using IDisposable lease = supervisorLock.TryAcquireRunner(profile) ?? throw new BuildPaneException("The runner is running.");
        RunnerRelease release = await downloader.GetLatestReleaseAsync(cancellationToken);
        string archive = await downloader.DownloadAsync(release, progress is null ? null : new Progress<DownloadProgress>(value => progress.Report(new(ProvisioningStage.Downloading, value))), cancellationToken);
        string temporary = profile.InstallDirectory + "." + Guid.NewGuid().ToString("N");
        string backup = profile.InstallDirectory + ".backup-" + Guid.NewGuid().ToString("N");
        await downloader.ExtractAsync(archive, temporary, cancellationToken);
        bool installed = false;
        try
        {
            Directory.Move(profile.InstallDirectory, backup);
            foreach (string name in new[] { ".runner", ".credentials", ".credentials_rsaparams", ".env", ".path", profile.WorkDirectory })
            {
                string source = Path.IsPathFullyQualified(name) ? name : Path.Combine(backup, name);
                string destination = Path.IsPathFullyQualified(name) ? name : Path.Combine(temporary, name);
                if (File.Exists(source)) File.Move(source, destination, true);
                else if (Directory.Exists(source)) Directory.Move(source, destination);
            }
            Directory.Move(temporary, profile.InstallDirectory);
            installed = true;
            return release.Version;
        }
        catch
        {
            if (Directory.Exists(backup) && !Directory.Exists(profile.InstallDirectory)) Directory.Move(backup, profile.InstallDirectory);
            throw;
        }
        finally { if (Directory.Exists(temporary)) Directory.Delete(temporary, true); if (installed && Directory.Exists(backup)) Directory.Delete(backup, true); }
    }
}
