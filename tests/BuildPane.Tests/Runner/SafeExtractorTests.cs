using System.IO.Compression;
using System.Formats.Tar;
using BuildPane.Core.Models;
using BuildPane.Runner.Distribution;

namespace BuildPane.Tests.Runner;

public sealed class SafeExtractorTests
{
    [Fact]
    public void Real_runner_archives_extract_when_explicitly_supplied()
    {
        string? directory = Environment.GetEnvironmentVariable("BUILDPANE_REAL_RUNNER_ARCHIVES");
        if (directory is null) return;
        foreach (string rid in new[] { "linux-x64", "osx-arm64" })
        {
            string archive = Path.Combine(directory, $"actions-runner-{rid}-2.339.1.tar.gz");
            string destination = Path.Combine(directory, rid);
            SafeExtractor.Extract(archive, destination);
            Assert.True(File.Exists(Path.Combine(destination, "bin", "Runner.Listener")));
            Assert.True(File.Exists(Path.Combine(destination, "externals", "node24", "lib", "node_modules", "npm", ".npmrc")));
            Assert.Equal(0, new FileInfo(Path.Combine(destination, "externals", "node24", "lib", "node_modules", "npm", ".npmrc")).Length);
        }
    }

    [Fact]
    public void Tar_extracts_empty_regular_files()
    {
        string root = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            string archive = Path.Combine(root, "runner.tar.gz"), destination = Path.Combine(root, "extract");
            using (var stream = File.Create(archive))
            using (var gzip = new GZipStream(stream, CompressionMode.Compress))
            using (var tar = new TarWriter(gzip))
                tar.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, "externals/node24/.npmrc"));
            SafeExtractor.Extract(archive, destination);
            Assert.Equal(0, new FileInfo(Path.Combine(destination, "externals/node24/.npmrc")).Length);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void Traversal_is_rejected_and_empty_destination_is_removed()
    {
        string root = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            string archive = Path.Combine(root, "runner.zip"), destination = Path.Combine(root, "extract");
            using (ZipArchive zip = ZipFile.Open(archive, ZipArchiveMode.Create))
            {
                using var writer = new StreamWriter(zip.CreateEntry("../outside").Open());
                writer.Write("bad");
            }
            Assert.Throws<BuildPaneException>(() => SafeExtractor.Extract(archive, destination));
            Assert.False(Directory.Exists(destination));
        }
        finally { Directory.Delete(root, true); }
    }
}
