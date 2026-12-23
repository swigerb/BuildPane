using BuildPane.Core.Logging;
using BuildPane.Core.Models;
using BuildPane.Core.Redaction;

namespace BuildPane.Tests.Core;

public sealed class LogHubTests
{
    [Fact]
    public async Task Publishes_redacted_lines_with_sequences_and_capacity()
    {
        var hub = new LogHub(new SecretRedactor(), TimeProvider.System, 2);
        hub.Publish("r", LogSource.Stdout, LogSeverity.Info, "first\npassword=hidden\nthird");
        using var cancellation = new CancellationTokenSource();
        await using var entries = hub.SubscribeAsync(cancellation.Token).GetAsyncEnumerator(TestContext.Current.CancellationToken);
        Assert.True(await entries.MoveNextAsync());
        Assert.Equal(2, entries.Current.Sequence);
        Assert.DoesNotContain("hidden", entries.Current.Text);
        Assert.True(await entries.MoveNextAsync());
        Assert.Equal("third", entries.Current.Text);
    }
}
