using System.Security.Cryptography;
using System.Text;
using BuildPane.Core.Configuration;
using BuildPane.Runner.Supervision;

namespace BuildPane.Tests;

internal static class TestRunnerLocks
{
    internal static string PathFor(string home, string installDirectory)
    {
        string directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(installDirectory));
        if (OperatingSystem.IsWindows()) directory = directory.ToUpperInvariant();
        string key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(directory)));
        return Path.Combine(new SupervisorLock(new AppPaths(home)).RunnerLockDirectory, key + ".lock");
    }

    internal static void Delete(string home, string installDirectory) => DeleteFile(PathFor(home, installDirectory));

    internal static void DeleteFile(string file)
    {
        try { File.Delete(file); }
        catch (DirectoryNotFoundException) when (!Directory.Exists(Path.GetDirectoryName(file))) { }
    }
}
