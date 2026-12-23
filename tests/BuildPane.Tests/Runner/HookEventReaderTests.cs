using System.Text.Json;
using BuildPane.Core.Configuration;
using BuildPane.Core.Models;
using BuildPane.Core.Serialization;
using BuildPane.Runner.Hooks;

namespace BuildPane.Tests.Runner;

public sealed class HookEventReaderTests
{
    [Fact]
    public async Task Deletes_malformed_and_foreign_events_but_yields_valid_ones()
    {
        string root = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        try
        {
            var paths = new AppPaths(root);
            string directory = Path.Combine(paths.EventsDirectory, "r");
            Directory.CreateDirectory(directory);
            File.WriteAllText(Path.Combine(directory, "a.json"), "{bad");
            File.WriteAllText(Path.Combine(directory, "b.json"), JsonSerializer.Serialize(new HookEvent { Kind = HookEventKind.JobStarted, RunnerId = "other", Timestamp = DateTimeOffset.UtcNow }, WireJsonContext.Default.HookEvent));
            File.WriteAllText(Path.Combine(directory, "c.json"), JsonSerializer.Serialize(new HookEvent { Kind = HookEventKind.JobStarted, RunnerId = "r", Timestamp = DateTimeOffset.UtcNow }, WireJsonContext.Default.HookEvent));
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            await using var reader = new HookEventReader(paths, TimeProvider.System).ReadAllAsync("r", timeout.Token).GetAsyncEnumerator(TestContext.Current.CancellationToken);
            Assert.True(await reader.MoveNextAsync());
            Assert.Equal("r", reader.Current.RunnerId);
            Assert.Empty(Directory.EnumerateFiles(directory));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }
}
