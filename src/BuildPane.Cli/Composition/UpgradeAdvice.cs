using BuildPane.Core.Models;

namespace BuildPane.Cli.Composition;

/// <summary>How to get a newer version, depending on how this one was installed.</summary>
internal static class UpgradeAdvice
{
    internal static string For(ReleaseVersion version) => For(version, Environment.ProcessPath, AppContext.BaseDirectory);

    /// <param name="executable">The program that runs, which is <c>dotnet</c> for some installations of the tool.</param>
    internal static string For(ReleaseVersion version, string? executable, string directory)
    {
        string[] places = [Normal(Resolve(executable)), Normal(directory)];
        // The .NET tool keeps its files in a folder named .store beside its launcher.
        if (places.Any(place => place.Contains("/.store/buildpane/", StringComparison.OrdinalIgnoreCase)) || executable is not null && Directory.Exists(Path.Combine(Path.GetDirectoryName(executable) ?? "", ".store", "buildpane")))
        {
            bool global = places.Any(place => place.Contains("/.dotnet/tools/", StringComparison.OrdinalIgnoreCase));
            return $"dotnet tool update {(global ? "-g" : "--tool-path <folder>")} BuildPane" + (version.IsPrerelease ? " --version " + version : "");
        }
        if (places.Any(place => place.Contains("/Cellar/buildpane/", StringComparison.OrdinalIgnoreCase))) return "brew upgrade buildpane";
        if (places.Any(place => place.Contains("/WinGet/Packages/Swigerb.BuildPane", StringComparison.OrdinalIgnoreCase))) return "winget upgrade Swigerb.BuildPane";
        return Page(version);
    }

    internal static string Page(ReleaseVersion version) => "https://github.com/swigerb/BuildPane/releases/tag/v" + version;

    /// <summary>Homebrew and Winget put a link on the path.</summary>
    private static string? Resolve(string? path)
    {
        try { return path is null ? null : File.ResolveLinkTarget(path, true)?.FullName ?? path; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return path; }
    }

    private static string Normal(string? path) => (path ?? "").Replace('\\', '/') + "/";
}
