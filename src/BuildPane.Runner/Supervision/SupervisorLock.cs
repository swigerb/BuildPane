using System.Security.Cryptography;
using System.Text;
using BuildPane.Core.Abstractions;
using BuildPane.Core.Models;
using BuildPane.Runner.Provisioning;

namespace BuildPane.Runner.Supervision;

public sealed class SupervisorLock(IAppPaths paths, string? runnerLockDirectory = null) : ISupervisorLock
{
    private readonly string runnerLocks = ResolveRunnerLockDirectory(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify),
        runnerLockDirectory ?? ConfiguredDirectory());

    internal string RunnerLockDirectory => runnerLocks;

    private static string? ConfiguredDirectory()
    {
        string? directory = Environment.GetEnvironmentVariable("BUILDPANE_RUNNER_LOCK_DIRECTORY");
        return string.IsNullOrWhiteSpace(directory) ? null : directory;
    }

    internal static string ResolveRunnerLockDirectory(string? localApplicationData, string? runnerLockDirectory = null)
    {
        if (runnerLockDirectory is null)
        {
            if (string.IsNullOrWhiteSpace(localApplicationData))
                throw new BuildPaneException("Cannot determine the supervisor runner lock directory: local application data is unavailable.");
            runnerLockDirectory = Path.Combine(localApplicationData, "BuildPane", "locks");
        }
        if (!Path.IsPathFullyQualified(runnerLockDirectory))
            throw new BuildPaneException($"The supervisor runner lock directory must be fully qualified: '{runnerLockDirectory}'.");
        return runnerLockDirectory;
    }

    public IDisposable? TryAcquire() => Acquire(Path.Combine(paths.StateDirectory, "supervisor.lock"));
    public IDisposable? TryAcquireRunner(RunnerProfile profile)
    {
        string directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(profile.InstallDirectory));
        if (OperatingSystem.IsWindows()) directory = directory.ToUpperInvariant();
        string key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(directory)));
        return Acquire(Path.Combine(runnerLocks, key + ".lock"));
    }
    public IDisposable? TryAcquireCleaning(RunnerProfile profile)
    {
        string directory;
        try { directory = RunnerPaths.Resolve(profile.InstallDirectory); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        { throw new BuildPaneException("Cannot resolve the runner cleanup lock: " + error.Message, error); }
        if (OperatingSystem.IsWindows()) directory = directory.ToUpperInvariant();
        string key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(directory)));
        return Acquire(Path.Combine(runnerLocks, key + ".clean.lock"));
    }
    public bool IsHeld()
    {
        using IDisposable? lease = TryAcquire();
        return lease is null;
    }

    private static FileStream? Acquire(string path)
    {
        string parent = Path.GetDirectoryName(path)!;
        try
        {
            if (OperatingSystem.IsWindows()) Directory.CreateDirectory(parent);
            else Directory.CreateDirectory(parent, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        catch (UnauthorizedAccessException error) { throw new BuildPaneException($"Cannot access supervisor lock '{path}': {error.Message}", error); }
        catch (IOException error) { throw new BuildPaneException($"Cannot create supervisor lock directory '{parent}': {error.Message}", error); }
        try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException error) { throw new BuildPaneException($"Cannot access supervisor lock '{path}': {error.Message}", error); }
    }
}
