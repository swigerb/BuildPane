using System.Formats.Tar;
using System.IO.Compression;
using BuildPane.Core.Models;

namespace BuildPane.Runner.Distribution;

internal static class SafeExtractor
{
    internal static void Extract(string archive, string destination)
    {
        string root = Path.GetFullPath(destination);
        if (Directory.Exists(root) && Directory.EnumerateFileSystemEntries(root).Any()) throw new BuildPaneException("Runner extraction requires an empty directory.");
        Directory.CreateDirectory(root);
        bool success = false;
        try
        {
            if (archive.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            {
                using ZipArchive zip = ZipFile.OpenRead(archive);
                foreach (ZipArchiveEntry entry in zip.Entries)
                {
                    string path = Target(root, entry.FullName);
                    if (entry.FullName.EndsWith('/')) Directory.CreateDirectory(path);
                    else
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                        if (entry.ExternalAttributes >> 16 is int mode && (mode & 0xF000) == 0xA000)
                        {
                            using var reader = new StreamReader(entry.Open());
                            Link(root, path, reader.ReadToEnd());
                        }
                        else entry.ExtractToFile(path);
                        if (!OperatingSystem.IsWindows() && (entry.ExternalAttributes >> 16 & 0x1FF) is int permissions && permissions != 0)
                            File.SetUnixFileMode(path, (UnixFileMode)permissions);
                    }
                }
            }
            else
            {
                using FileStream file = File.OpenRead(archive);
                using var gzip = new GZipStream(file, CompressionMode.Decompress);
                using var tar = new TarReader(gzip);
                while (tar.GetNextEntry() is TarEntry entry)
                {
                    string path = Target(root, entry.Name);
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    if (entry.EntryType == TarEntryType.Directory) Directory.CreateDirectory(path);
                    else if (entry.EntryType is TarEntryType.RegularFile or TarEntryType.V7RegularFile or TarEntryType.ContiguousFile)
                    {
                        using FileStream output = new(path, FileMode.CreateNew);
                        if (entry.DataStream is Stream input)
                        {
                            using (input) input.CopyTo(output);
                        }
                        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, entry.Mode & (UnixFileMode)0x1FF);
                    }
                    else if (entry.EntryType is TarEntryType.SymbolicLink or TarEntryType.HardLink)
                        Link(root, path, entry.LinkName!, entry.EntryType == TarEntryType.HardLink);
                    else throw new BuildPaneException("Unsupported entry in runner archive.");
                }
            }
            success = true;
        }
        finally
        {
            if (!success) Directory.Delete(root, true);
        }
    }

    private static string Target(string root, string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Contains('\0') || Path.IsPathRooted(name) || name.Contains('\\')) throw new BuildPaneException("Unsafe path in runner archive.");
        string[] parts = name.Split('/');
        if (parts.Any(part => part == "..")) throw new BuildPaneException("Unsafe path in runner archive.");
        string path = Path.GetFullPath(Path.Combine([root, .. parts]));
        if (!path.StartsWith(Path.TrimEndingDirectorySeparator(root) + Path.DirectorySeparatorChar, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal) && path != root) throw new BuildPaneException("Unsafe path in runner archive.");
        if (path != root)
        {
            string? parent = Path.GetDirectoryName(path);
            while (parent is not null && parent != root)
            {
                if (Directory.Exists(parent) && new DirectoryInfo(parent).LinkTarget is not null) throw new BuildPaneException("Archive path traverses a link.");
                parent = Path.GetDirectoryName(parent);
            }
        }
        return path;
    }

    private static void Link(string root, string path, string target, bool hard = false)
    {
        if (Path.IsPathRooted(target)) throw new BuildPaneException("Unsafe link in runner archive.");
        string resolved = hard ? Target(root, target) : Path.GetFullPath(Path.Combine(Path.GetDirectoryName(path)!, target));
        if (!resolved.StartsWith(Path.TrimEndingDirectorySeparator(root) + Path.DirectorySeparatorChar, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal) && resolved != root) throw new BuildPaneException("Unsafe link in runner archive.");
        if (hard) File.CreateHardLink(path, resolved);
        else File.CreateSymbolicLink(path, target);
    }
}
