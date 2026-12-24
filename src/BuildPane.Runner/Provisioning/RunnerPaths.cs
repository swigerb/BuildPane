namespace BuildPane.Runner.Provisioning;

internal static class RunnerPaths
{
    internal static string Resolve(string path)
    {
        string full = Path.GetFullPath(path);
        string root = Path.GetPathRoot(full)!;
        string resolved = root;
        foreach (string component in Path.GetRelativePath(root, full).Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries))
        {
            if (component == ".") continue;
            resolved = Path.GetFullPath(Path.Combine(resolved, component));
            FileAttributes attributes;
            try { attributes = File.GetAttributes(resolved); }
            catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { continue; }
            if ((attributes & FileAttributes.ReparsePoint) == 0) continue;
            FileSystemInfo info = (attributes & FileAttributes.Directory) != 0 ? new DirectoryInfo(resolved) : new FileInfo(resolved);
            resolved = info.ResolveLinkTarget(true)?.FullName
                ?? throw new IOException($"Could not resolve link '{resolved}'.");
        }
        return Path.TrimEndingDirectorySeparator(resolved);
    }

    internal static bool Same(string first, string second) =>
        StringComparer.Equals(Path.TrimEndingDirectorySeparator(first), Path.TrimEndingDirectorySeparator(second));

    internal static bool Contains(string parent, string child)
    {
        parent = Path.TrimEndingDirectorySeparator(parent);
        child = Path.TrimEndingDirectorySeparator(child);
        return Same(parent, child) || child.StartsWith(Path.EndsInDirectorySeparator(parent) ? parent : parent + Path.DirectorySeparatorChar, Comparison);
    }

    private static StringComparison Comparison => OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
    private static StringComparer StringComparer => OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
}
