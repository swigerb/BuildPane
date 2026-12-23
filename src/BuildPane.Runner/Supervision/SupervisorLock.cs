using System.Security.Cryptography;
using System.Text;
using BuildPane.Core.Abstractions;
using BuildPane.Core.Models;

namespace BuildPane.Runner.Supervision;

public sealed class SupervisorLock(IAppPaths paths) : ISupervisorLock
{
    public IDisposable? TryAcquire() => Acquire(Path.Combine(paths.StateDirectory, "supervisor.lock"));
    public IDisposable? TryAcquireRunner(RunnerProfile profile)
    {
        string directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(profile.InstallDirectory));
        if (OperatingSystem.IsWindows()) directory = directory.ToUpperInvariant();
        string key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(directory)));
        string parent = Path.GetDirectoryName(directory) ?? paths.StateDirectory;
        return Acquire(Path.Combine(parent, ".buildpane-" + key + ".lock"));
    }
    public bool IsHeld()
    {
        using IDisposable? lease = TryAcquire();
        return lease is null;
    }

    private static FileStream? Acquire(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException) { return null; }
    }
}
