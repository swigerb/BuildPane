namespace BuildPane.Runner.Provisioning;

internal static class RunnerPaths
{
    private const int MaxLinks = 40;

    internal static string Resolve(string path)
    {
        string full = Path.GetFullPath(path);
        string root = Path.GetPathRoot(full)!;
        string resolved = root;
        var pending = new LinkedList<string>(Components(full, root));
        int links = 0;
        while (pending.First is { } next)
        {
            string component = next.Value;
            pending.RemoveFirst();
            if (component == ".") continue;
            if (component == "..")
            {
                resolved = Path.GetDirectoryName(resolved) ?? root;
                continue;
            }
            resolved = Path.Combine(resolved, component);
            FileAttributes attributes;
            try { attributes = File.GetAttributes(resolved); }
            catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { continue; }
            if ((attributes & FileAttributes.ReparsePoint) == 0) continue;
            if (++links > MaxLinks) throw new IOException($"Too many links while resolving '{path}'.");
            FileSystemInfo info = (attributes & FileAttributes.Directory) != 0 ? new DirectoryInfo(resolved) : new FileInfo(resolved);
            string target = info.ResolveLinkTarget(false)?.FullName ?? throw new IOException($"Could not resolve link '{resolved}'.");
            if (!OperatingSystem.IsWindows() && info.LinkTarget is string raw) target = raw;
            if (!Path.IsPathFullyQualified(target))
                target = Absolute(Path.Combine(Path.GetDirectoryName(resolved)!, target));
            root = Path.GetPathRoot(target)!;
            resolved = root;
            LinkedListNode<string>? position = null;
            foreach (string part in Components(target, root))
            {
                position = position is null ? pending.AddFirst(part) : pending.AddAfter(position, part);
            }
        }
        return Path.TrimEndingDirectorySeparator(resolved);
    }

    private static string Absolute(string path)
    {
        if (Path.IsPathFullyQualified(path)) return path;
        if (Path.IsPathRooted(path))
        {
            string root = Path.GetPathRoot(Environment.CurrentDirectory)!;
            return Path.Combine(root, path.TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        }
        if (OperatingSystem.IsWindows() && path.Length >= 2 && path[1] == ':') return Path.GetFullPath(path);
        return Path.Combine(Environment.CurrentDirectory, path);
    }

    private static string[] Components(string path, string root) =>
        path[root.Length..].Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);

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
