using System.ComponentModel;

namespace BuildPane.Runner.Processes;

/// <summary>Finds the programs that BuildPane starts by name, the same way on every system.</summary>
public static class ProgramPath
{
    private const int FileNotFound = 2;

    /// <summary>The full path of a program: from the system's own folder on Windows, then from the absolute folders on the PATH.</summary>
    /// <param name="program">A name. Anything with a folder in it is returned as it is.</param>
    /// <exception cref="Win32Exception">There is no such program.</exception>
    public static string Resolve(string program) => Find(program) ?? throw new Win32Exception(FileNotFound, $"{program} was not found on the PATH.");

    public static string? Find(string program) => Find(program, OperatingSystem.IsWindows(), Environment.GetEnvironmentVariable("PATH"),
        OperatingSystem.IsWindows() ? Environment.SystemDirectory : null, Runs);

    internal static string? Find(string program, bool windows, string? path, string? system, Func<string, bool> runs)
    {
        if (program.Contains('/') || windows && program.AsSpan().ContainsAny('\\', ':')) return program;
        string file = windows && !Path.HasExtension(program) ? program + ".exe" : program;
        IEnumerable<string> folders = (path ?? "").Split(windows ? ';' : ':', StringSplitOptions.RemoveEmptyEntries).Select(folder => windows ? folder.Trim().Trim('"') : folder);
        if (system is not null) folders = folders.Prepend(system);
        return folders.Where(folder => Absolute(folder, windows)).Select(folder => folder.TrimEnd('/', '\\') + (windows ? '\\' : '/') + file).FirstOrDefault(runs);
    }

    // A relative folder means another place in every working directory.
    private static bool Absolute(string folder, bool windows) => windows
        ? folder.StartsWith(@"\\", StringComparison.Ordinal) || folder.Length >= 3 && char.IsAsciiLetter(folder[0]) && folder[1] == ':' && folder[2] is '\\' or '/'
        : folder.StartsWith('/');

    private static bool Runs(string path)
    {
        if (!File.Exists(path)) return false;
        const UnixFileMode Execute = UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;
        try { return OperatingSystem.IsWindows() || (File.GetUnixFileMode(path) & Execute) != 0; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
    }
}
