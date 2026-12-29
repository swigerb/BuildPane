using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using BuildPane.Core.Abstractions;
using BuildPane.Core.Models;
using BuildPane.Core.Redaction;

namespace BuildPane.Core.Logging;

public sealed class LogHub(ISecretRedactor redactor, TimeProvider time, int capacity = 2000, string? logPath = null, string? jobLogPath = null, long maxLogBytes = 1024 * 1024) : ILogHub
{
    private readonly object gate = new();
    private readonly Queue<LogEntry> history = new();
    private readonly List<Channel<LogEntry>> subscribers = [];
    private readonly Dictionary<(string? RunnerId, LogSource Source), PrivateKeyLines> keys = [];
    private long sequence;
    private int capacity = capacity;
    private bool writeWarning;
    private static readonly Regex Escapes = new(
        @"(?:\x1b\[[0-?]*[ -/]*[@-~]|\x9b[0-?]*[ -/]*[@-~]|\x1b\][^\x07\x1b\x9c]*(?:\x07|\x1b\\|\x9c)|\x9d[^\x07\x1b\x9c]*(?:\x07|\x1b\\|\x9c)|\x1b[P^_X][^\x1b\x9c]*(?:\x1b\\|\x9c)|[\x90\x98\x9e\x9f][^\x1b\x9c]*(?:\x1b\\|\x9c)|\x1b[ -/]*[0-~])",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    private readonly long maxLogBytes = maxLogBytes > Environment.NewLine.Length ? maxLogBytes : throw new ArgumentOutOfRangeException(nameof(maxLogBytes));

    public void Publish(string? runnerId, LogSource source, LogSeverity severity, string text, DateTimeOffset? timestamp = null)
    {
        ArgumentNullException.ThrowIfNull(text);
        lock (gate)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
            string clean = Strip(text);
            redactor.Redact(clean);
            if (!keys.TryGetValue((runnerId, source), out PrivateKeyLines? key)) keys[(runnerId, source)] = key = new();
            foreach (string line in clean.Length == 0 ? [""] : clean.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
            {
                var entry = new LogEntry(++sequence, timestamp ?? time.GetUtcNow(), runnerId is null ? null : redactor.Redact(Strip(runnerId)), source, severity, redactor.Redact(key.Mask(line)));
                history.Enqueue(entry);
                while (history.Count > capacity) history.Dequeue();
                foreach (Channel<LogEntry> subscriber in subscribers)
                    subscriber.Writer.TryWrite(entry);
                if ((source == LogSource.Step ? jobLogPath ?? logPath : logPath) is { } path) Write(entry, path);
            }
        }
    }

    public void Configure(int lines)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(lines);
        lock (gate)
        {
            capacity = lines;
            while (history.Count > capacity) history.Dequeue();
        }
    }

    public async IAsyncEnumerable<LogEntry> SubscribeAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        Channel<LogEntry> channel;
        lock (gate)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
            channel = Channel.CreateBounded<LogEntry>(new BoundedChannelOptions(capacity)
            {
                FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true, AllowSynchronousContinuations = false,
            });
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

    private void Write(LogEntry entry, string logPath)
    {
        try
        {
            string parent = Path.GetDirectoryName(logPath)!;
            if (!Directory.Exists(parent))
            {
                if (OperatingSystem.IsWindows()) Directory.CreateDirectory(parent);
                else Directory.CreateDirectory(parent, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
            string runner = entry.RunnerId is null ? "" : $" [{entry.RunnerId}]";
            string line = FormattableString.Invariant($"{entry.Timestamp:O}{runner} [{entry.Severity}] {entry.Text}") + Environment.NewLine;
            byte[] bytes = Encoding.UTF8.GetBytes(line);
            if (bytes.Length > maxLogBytes)
            {
                string ending = Environment.NewLine;
                int available = checked((int)maxLogBytes) - Encoding.UTF8.GetByteCount(ending);
                int length = 0;
                int count = 0;
                while (length < line.Length - ending.Length && count + Encoding.UTF8.GetByteCount(line.AsSpan(length, 1)) <= available)
                    count += Encoding.UTF8.GetByteCount(line.AsSpan(length++, 1));
                bytes = Encoding.UTF8.GetBytes(line[..length] + ending);
            }
            if (File.Exists(logPath) && new FileInfo(logPath).Length + bytes.Length > maxLogBytes)
            {
                string previous = logPath + ".1";
                File.Move(logPath, previous, true);
            }
            using var file = new FileStream(logPath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(logPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            file.Write(bytes);
            writeWarning = false;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            if (!writeWarning)
            {
                writeWarning = true;
                Console.Error.WriteLine("Could not write the daemon log: " + error.Message);
            }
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
