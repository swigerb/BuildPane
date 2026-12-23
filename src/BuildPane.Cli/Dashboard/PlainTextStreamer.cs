using System.Text.Json;
using BuildPane.Cli.Dashboard.Panes;
using BuildPane.Core.Abstractions;
using BuildPane.Core.Models;
using BuildPane.Core.Serialization;

namespace BuildPane.Cli.Dashboard;

public sealed class PlainTextStreamer(TextWriter output, IDashboardSource source, bool json)
{
    public async Task<string?> RunAsync(CancellationToken cancellationToken = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        await using var logs = source.ReadLogsAsync(linked.Token).GetAsyncEnumerator(cancellationToken);
        Task<bool> next = logs.MoveNextAsync().AsTask();
        Task<string?> completion = source.Completion;
        while (true)
        {
            if (next.IsCompleted)
            {
                if (!await next)
                {
                    return await completion.WaitAsync(cancellationToken);
                }
                await WriteAsync(logs.Current, cancellationToken);
                next = logs.MoveNextAsync().AsTask();
            }
            if (completion.IsCompleted)
            {
                while (next.IsCompleted && await next)
                {
                    await WriteAsync(logs.Current, cancellationToken);
                    next = logs.MoveNextAsync().AsTask();
                }
                return await completion;
            }
            if (await Task.WhenAny(next, completion) == completion)
            {
                while (next.IsCompleted && await next)
                {
                    await WriteAsync(logs.Current, cancellationToken);
                    next = logs.MoveNextAsync().AsTask();
                }
                return await completion;
            }
        }
    }

    private async Task WriteAsync(LogEntry entry, CancellationToken cancellationToken)
    {
        if (json)
        {
            LogEntry safe = entry with { Text = PaneContent.Clean(entry.Text) };
            await output.WriteLineAsync(JsonSerializer.Serialize(safe, WireJsonContext.Default.LogEntry).AsMemory(), cancellationToken);
        }
        else
        {
            string text = PaneContent.Clean(entry.Text);
            await output.WriteLineAsync(FormattableString.Invariant($"{entry.Timestamp:O} [{entry.Severity}] {text}").AsMemory(), cancellationToken);
        }
    }
}
