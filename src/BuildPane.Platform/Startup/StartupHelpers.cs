using System.ComponentModel;
using System.Xml.Linq;
using BuildPane.Core.Abstractions;
using BuildPane.Core.Models;

namespace BuildPane.Platform.Startup;

internal static class StartupHelpers
{
    internal const string Label = "com.swigerb.buildpane";
    internal const string WindowsTask = "BuildPane";
    internal const string ServiceEnvironment = "BUILDPANE_SERVICE";

    internal static string Home(string? supplied) => supplied ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    internal static IReadOnlyDictionary<string, string> EnvironmentValues()
    {
        return EnvironmentValues(Environment.GetEnvironmentVariable("DOTNET_ROOT"), Environment.GetEnvironmentVariable("PATH"),
            Environment.GetEnvironmentVariable("BUILDPANE_HOME"), Environment.GetEnvironmentVariable("BUILDPANE_RUNNER_LOCK_DIRECTORY"));
    }

    internal static IReadOnlyDictionary<string, string> ServiceEnvironmentValues()
    {
        var values = new Dictionary<string, string>(EnvironmentValues(), StringComparer.Ordinal) { [ServiceEnvironment] = "1" };
        return values;
    }

    internal static IReadOnlyDictionary<string, string> EnvironmentValues(string? root, string? path, string? buildHome, string? runnerLockDirectory = null)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        string separator = OperatingSystem.IsWindows() ? ";" : ":";
        string home = Home(null);
        string tools = Path.Combine(home, ".dotnet", "tools");
        var parts = (path ?? "").Split(separator, StringSplitOptions.RemoveEmptyEntries).ToList();
        if (!parts.Contains(tools, StringComparer.OrdinalIgnoreCase)) parts.Add(tools);
        if (string.IsNullOrEmpty(path) && !OperatingSystem.IsWindows())
            parts.AddRange(["/usr/local/bin", "/usr/bin", "/bin", "/usr/sbin", "/sbin"]);
        values["PATH"] = string.Join(separator, parts);
        if (!string.IsNullOrEmpty(root)) values["DOTNET_ROOT"] = root;
        if (!string.IsNullOrEmpty(buildHome)) values["BUILDPANE_HOME"] = buildHome;
        if (!string.IsNullOrWhiteSpace(runnerLockDirectory)) values["BUILDPANE_RUNNER_LOCK_DIRECTORY"] = runnerLockDirectory;
        return values;
    }

    internal static List<string> Command(LaunchCommand launch, params string[] arguments)
    {
        var command = new List<string> { Resolve(launch.FileName) };
        command.AddRange(launch.LeadingArguments);
        command.AddRange(arguments);
        return command;
    }

    private static string Resolve(string file)
    {
        if (Path.IsPathRooted(file) || !string.Equals(file, "buildpane", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(file, "buildpane.exe", StringComparison.OrdinalIgnoreCase)) return file;
        string name = OperatingSystem.IsWindows() ? "buildpane.exe" : "buildpane";
        string? path = Environment.GetEnvironmentVariable("PATH");
        if (path is not null)
            foreach (string directory in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
                if (File.Exists(Path.Combine(directory, name))) return Path.Combine(directory, name);
        return Path.Combine(Home(null), ".dotnet", "tools", name);
    }

    internal static async Task<ProcessResult> RunAsync(IProcessRunner runner, string executable, IEnumerable<string> arguments,
        CancellationToken cancellationToken, bool optional = false)
    {
        try
        {
            var result = await runner.RunAsync(new ProcessSpec(executable, [.. arguments]), TimeSpan.FromSeconds(20), cancellationToken);
            if (result.ExitCode != 0 && !optional)
                throw new BuildPaneException($"{executable} failed: {Clean(result.StandardError, result.StandardOutput)}");
            return result;
        }
        catch (Exception e) when (e is Win32Exception or FileNotFoundException)
        {
            if (optional) return new ProcessResult(1, "", "");
            throw new BuildPaneException($"Could not run {executable}: {e.Message}", e);
        }
    }

    internal static string Clean(string error, string output) => string.IsNullOrWhiteSpace(error) ? output.Trim() : error.Trim();

    internal static string Element(XElement? element) => element?.Value ?? "";

    internal static string QuotePowerShell(string value) => "'" + value.Replace("'", "''", StringComparison.Ordinal) + "'";

    internal static string QuoteWindows(string value)
    {
        var result = new System.Text.StringBuilder("\"");
        int backslashes = 0;
        foreach (char c in value)
        {
            if (c == '\\') { backslashes++; continue; }
            if (c == '"') result.Append('\\', backslashes * 2 + 1).Append(c);
            else result.Append('\\', backslashes).Append(c);
            backslashes = 0;
        }
        return result.Append('\\', backslashes * 2).Append('"').ToString();
    }

    internal static string QuoteSystemd(string value, bool expandVariables = true)
    {
        var escaped = value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal)
            .Replace("%", "%%", StringComparison.Ordinal)
            .Replace("\r", "\\r", StringComparison.Ordinal).Replace("\n", "\\n", StringComparison.Ordinal);
        if (expandVariables) escaped = escaped.Replace("$", "$$", StringComparison.Ordinal);
        return "\"" + escaped + "\"";
    }

    internal static void PrivateDirectory(string path)
    {
        if (!Directory.Exists(path))
        {
            if (OperatingSystem.IsWindows()) Directory.CreateDirectory(path);
            else Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }
}
