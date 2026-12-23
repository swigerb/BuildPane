using System.IO.Compression;
using BuildPane.Core.Models;
using BuildPane.Runner.Distribution;

namespace BuildPane.Tests.Runner;

public sealed class SafeExtractorTests
{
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
