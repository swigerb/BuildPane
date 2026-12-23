using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using BuildPane.Core.Abstractions;
using BuildPane.Core.Models;

namespace BuildPane.Core.Logging;

public sealed class LogHub(ISecretRedactor redactor, TimeProvider time, int capacity = 2000) : ILogHub
{
    private readonly object gate = new();
    private readonly Queue<LogEntry> history = new();
    private readonly List<Channel<LogEntry>> subscribers = [];
    private long sequence;
    private static readonly Regex Escapes = new(
        @"(?:\x1b\[[0-?]*[ -/]*[@-~]|\x9b[0-?]*[ -/]*[@-~]|\x1b\][^\x07\x1b\x9c]*(?:\x07|\x1b\\|\x9c)|\x9d[^\x07\x1b\x9c]*(?:\x07|\x1b\\|\x9c)|\x1b[P^_X][^\x1b\x9c]*(?:\x1b\\|\x9c)|[\x90\x98\x9e\x9f][^\x1b\x9c]*(?:\x1b\\|\x9c)|\x1b[ -/]*[0-~])",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    public void Publish(string? runnerId, LogSource source, LogSeverity severity, string text, DateTimeOffset? timestamp = null)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        lock (gate)
        {
            string clean = Strip(text);
            redactor.Redact(clean);
            foreach (string line in clean.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
            {
                var entry = new LogEntry(++sequence, timestamp ?? time.GetUtcNow(), runnerId is null ? null : redactor.Redact(Strip(runnerId)), source, severity, redactor.Redact(line));
                history.Enqueue(entry);
                if (history.Count > capacity) history.Dequeue();
                foreach (Channel<LogEntry> subscriber in subscribers)
                    subscriber.Writer.TryWrite(entry);
            }
        }
    }

    public async IAsyncEnumerable<LogEntry> SubscribeAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        Channel<LogEntry> channel = Channel.CreateBounded<LogEntry>(new BoundedChannelOptions(capacity)
        {
            FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true, AllowSynchronousContinuations = false,
        });
        lock (gate)
        {
            foreach (LogEntry entry in history) channel.Writer.TryWrite(entry);
            subscribers.Add(channel);
        }
        try
        {
            await foreach (LogEntry entry in channel.Reader.ReadAllAsync(cancellationToken)) yield return entry;
        }
        finally
        {
            lock (gate) subscribers.Remove(channel);
            channel.Writer.TryComplete();
        }
    }

    private static string Strip(string value)
    {
        value = Escapes.Replace(value, "");
        var output = new StringBuilder(value.Length);
        foreach (char c in value)
            if (!char.IsControl(c) || c is '\t' or '\r' or '\n') output.Append(c);
        return output.ToString();
    }
}
