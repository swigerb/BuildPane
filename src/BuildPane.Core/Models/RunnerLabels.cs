using System.Runtime.InteropServices;

namespace BuildPane.Core.Models;

public static class RunnerLabels
{
    /// <summary>
    /// Every label a workflow can use in <c>runs-on</c>: the ones GitHub assigns, then <paramref name="custom"/>.
    /// BuildPane never registers with <c>--no-default-labels</c>, so the assigned ones always exist.
    /// </summary>
    /// <param name="platform">Defaults to this computer, where every supervised runner lives.</param>
    /// <param name="architecture">Defaults to this computer.</param>
    public static IReadOnlyList<string> Effective(IEnumerable<string> custom, OSPlatform? platform = null, Architecture? architecture = null)
    {
        ArgumentNullException.ThrowIfNull(custom);
        OSPlatform system = platform ?? (OperatingSystem.IsWindows() ? OSPlatform.Windows : OperatingSystem.IsMacOS() ? OSPlatform.OSX : OSPlatform.Linux);
        string operatingSystem = system == OSPlatform.Windows ? "Windows" : system == OSPlatform.OSX ? "macOS" : "Linux";

        // The label describes the runner build, and only arm64 and x64 builds are ever installed.
        string build = (architecture ?? RuntimeInformation.OSArchitecture) == Architecture.Arm64 ? "ARM64" : "X64";
        return [.. new[] { "self-hosted", operatingSystem, build }.Concat(custom).Distinct(StringComparer.OrdinalIgnoreCase)];
    }
}
