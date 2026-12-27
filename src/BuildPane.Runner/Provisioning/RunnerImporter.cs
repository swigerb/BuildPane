using System.Text.Json;
using System.Text.RegularExpressions;
using BuildPane.Core.Abstractions;
using BuildPane.Core.Configuration;
using BuildPane.Core.Models;

namespace BuildPane.Runner.Provisioning;

public sealed class RunnerImporter(IConfigStore config, IHookManager hooks, ISupervisorLock supervisorLock) : IRunnerImporter
{
    private readonly Func<RunnerProfile, bool> isRunning = RunnerActivity.IsRunning;

    internal RunnerImporter(IConfigStore config, IHookManager hooks, ISupervisorLock supervisorLock, Func<RunnerProfile, bool> isRunning)
        : this(config, hooks, supervisorLock) => this.isRunning = isRunning;

    public async Task<InstalledRunner> InspectAsync(string directory, CancellationToken cancellationToken = default)
    {
        directory = Normalize(directory);
        if (!Directory.Exists(directory)) throw new BuildPaneException($"Folder '{directory}' does not exist.");
        if (directory.Any(char.IsWhiteSpace))
            throw new BuildPaneException($"The path '{directory}' contains whitespace, which breaks bash steps and job hooks. Remove this runner from GitHub, then use 'buildpane runner add' with a folder without whitespace.");
        string listener = Path.Combine(directory, "bin", OperatingSystem.IsWindows() ? "Runner.Listener.exe" : "Runner.Listener");
        if (!File.Exists(listener)) throw new BuildPaneException($"No GitHub Actions runner is installed in '{directory}'.");
        string settings = Path.Combine(directory, ".runner");
        if (!File.Exists(settings)) throw new BuildPaneException($"The runner in '{directory}' is not registered. Use 'buildpane runner add' with a new folder instead.");
        await RefuseKnownAsync(directory, cancellationToken);
        RefuseService(directory);
        if (IsRunning(directory)) throw Running(directory);
        return Parse(directory, await ReadAsync(settings, cancellationToken));
    }

    public async Task<ImportResult> ImportAsync(ImportRunnerRequest request, CancellationToken cancellationToken = default)
    {
        await InspectAsync(request.Directory, cancellationToken);
        BuildPaneConfig current = await config.LoadAsync(cancellationToken);
        RunnerProfile profile = new()
        {
            Id = Id(request.Name, request.Registration.Target, current.Runners.Select(runner => runner.Id).ToHashSet(StringComparer.Ordinal)),
            Name = request.Name, Scope = request.Registration.Scope, Target = request.Registration.Target, GitHubUrl = request.Registration.GitHubUrl,
            InstallDirectory = Normalize(request.Directory), WorkDirectory = request.WorkDirectory, Labels = request.Labels,
            RunnerGroup = request.RunnerGroup, Ephemeral = request.Ephemeral,
        };
        IReadOnlyList<string> errors = ConfigValidator.Validate(new() { Runners = [profile] });
        if (errors.Count != 0) throw new BuildPaneException("The runner cannot be imported: " + string.Join(" ", errors));

        // Keeps another BuildPane home from starting the runner meanwhile.
        using IDisposable lease = supervisorLock.TryAcquireRunner(profile) ?? throw Running(profile.InstallDirectory);
        try
        {
            // An earlier runner with this id may have left hook settings behind, which must not be chained here.
            await hooks.UninstallAsync(profile, cancellationToken);
            HookStatus status = await hooks.InstallAsync(profile, cancellationToken);
            // A running supervisor starts the runner as soon as it is saved, so saving comes last.
            await config.UpdateAsync(value => value with { Runners = [.. value.Runners, profile] }, cancellationToken);
            return new(profile, status);
        }
        catch (Exception error)
        {
            try { await hooks.UninstallAsync(profile, CancellationToken.None); }
            catch (Exception failure) when (failure is BuildPaneException or IOException or UnauthorizedAccessException)
            {
                string message = $"{error.Message} The previous job hooks could not be restored: {failure.Message}";
                if (error is OperationCanceledException canceled) throw new OperationCanceledException(message, canceled, canceled.CancellationToken);
                throw new BuildPaneException(message, error);
            }
            if (error is IOException or UnauthorizedAccessException) throw new BuildPaneException("Could not import the runner: " + error.Message, error);
            throw;
        }
    }

    private static string Normalize(string directory) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));

    private async Task RefuseKnownAsync(string directory, CancellationToken cancellationToken)
    {
        string resolved = RunnerPaths.Resolve(directory);
        foreach (RunnerProfile runner in (await config.LoadAsync(cancellationToken)).Runners)
            if (RunnerPaths.Same(RunnerPaths.Resolve(runner.InstallDirectory), resolved))
                throw new BuildPaneException($"BuildPane already manages this folder as runner '{runner.Id}'.");
    }

    /// <summary>
    /// An installed service is refused even when stopped: it would start the runner again at the next boot, and the
    /// runner cannot be unregistered while it exists.
    /// </summary>
    private static void RefuseService(string directory)
    {
        string file = Path.Combine(directory, ".service");
        if (!File.Exists(file)) return;
        string service = "";
        try { service = new string([.. File.ReadAllText(file).Trim().Where(value => !char.IsControl(value) && value is not ('\'' or '"'))]); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        string quoted = directory.Replace("'", "'\\''", StringComparison.Ordinal);
        string steps = OperatingSystem.IsWindows()
            ? $"In an elevated PowerShell, run: Stop-Service '{service}'; sc.exe delete '{service}'; Remove-Item -Force '{file.Replace("'", "''", StringComparison.Ordinal)}'"
            : OperatingSystem.IsMacOS() ? $"Run: cd '{quoted}' && ./svc.sh stop && ./svc.sh uninstall"
            : $"Run: cd '{quoted}' && sudo ./svc.sh stop && sudo ./svc.sh uninstall";
        throw new BuildPaneException($"This runner is installed as an operating system service{(service.Length == 0 ? "" : $" ({service})")}. Wait until it is idle, remove the service, and import again; the registration is kept. {steps}");
    }

    private bool IsRunning(string directory)
    {
        // Only the folder matters here.
        RunnerProfile profile = new() { Id = "import", Name = "import", Scope = RunnerScope.Repository, Target = "import/import", InstallDirectory = directory };
        using IDisposable? lease = supervisorLock.TryAcquireRunner(profile);
        return lease is null || isRunning(profile);
    }

    private static BuildPaneException Running(string directory) => new($"The runner in '{directory}' is running, or a runner of another user is and cannot be told apart. Wait until it is idle, stop it (Ctrl+C in its terminal, or stop whatever started it), and import again.");

    private static async Task<string> ReadAsync(string path, CancellationToken cancellationToken)
    {
        try { return await File.ReadAllTextAsync(path, cancellationToken); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw new BuildPaneException($"Could not read the runner settings '{path}': {error.Message}", error);
        }
    }

    private static InstalledRunner Parse(string directory, string json)
    {
        Dictionary<string, JsonElement> values = new(StringComparer.OrdinalIgnoreCase);
        try
        {
            using JsonDocument document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object) throw new JsonException();
            foreach (JsonProperty property in document.RootElement.EnumerateObject()) values[property.Name] = property.Value.Clone();
        }
        catch (JsonException error)
        {
            throw new BuildPaneException($"The runner settings in '{Path.Combine(directory, ".runner")}' are damaged, so the runner cannot start either. Remove it from GitHub and use 'buildpane runner add' with a new folder.", error);
        }
        string? group = Text("poolName");
        return new()
        {
            Directory = directory,
            AgentId = values.TryGetValue("agentId", out JsonElement id) && id.ValueKind == JsonValueKind.Number && id.TryGetInt64(out long number) && number > 0 ? number : null,
            Name = Text("agentName"),
            RegistrationUrl = Text("gitHubUrl"),
            WorkDirectory = Text("workFolder"),
            RunnerGroup = group is null || group.Equals("Default", StringComparison.OrdinalIgnoreCase) ? null : group,
            Ephemeral = values.TryGetValue("ephemeral", out JsonElement ephemeral) && ephemeral.ValueKind == JsonValueKind.True,
        };

        string? Text(string name)
        {
            if (!values.TryGetValue(name, out JsonElement value) || value.ValueKind != JsonValueKind.String) return null;
            try { return value.GetString() is { } text && !string.IsNullOrWhiteSpace(text) ? text : null; }
            catch (InvalidOperationException) { return null; } // Not valid Unicode.
        }
    }

    /// <summary>Runners are often named after the computer, so the same name can be in use for another repository.</summary>
    internal static string Id(string name, string target, IReadOnlySet<string> taken)
    {
        string id = Slug(name);
        if (id.Length == 0) id = "runner";
        if (!taken.Contains(id)) return id;
        string combined = (id + "-" + Slug(target.Split('/')[^1])).Trim('-');
        if (!taken.Contains(combined)) return combined;
        int number = 2;
        while (taken.Contains($"{combined}-{number}")) number++;
        return $"{combined}-{number}";
    }

    private static string Slug(string value) => Regex.Replace(value.ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');
}
