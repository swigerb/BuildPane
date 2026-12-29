using System.Globalization;
using System.Text;
using BuildPane.Core.Abstractions;
using BuildPane.Core.Models;

namespace BuildPane.Core.History;

/// <summary>Text files in <c>logs/jobs</c>. Their names start with the start of the job, so they can be removed together with its history.</summary>
public sealed class JobLogStore(IAppPaths paths, IConfigStore config, ILogHub log, TimeProvider time, long maxLogBytes = JobLogStore.MaxLogBytes) : IJobLogStore
{
    /// <summary>The middle of a longer log is left out. This also limits what a reader has to load.</summary>
    internal const long MaxLogBytes = 32L * 1024 * 1024;

    private const string NameTime = "yyyyMMdd'T'HHmmss'Z'";

    /// <summary>How long a log that nothing was written to stays open. A runner's last log waits for output that arrives late.</summary>
    private static readonly TimeSpan Idle = TimeSpan.FromHours(1);

    // Also held while old files are removed, because several runners can start a job at once.
    private readonly Dictionary<string, Writer> open = new(StringComparer.Ordinal);
    private bool failed;

    private DateTimeOffset Now => time.GetUtcNow();

    private string Folder => Path.Combine(paths.LogsDirectory, "jobs");

    internal string PathOf(JobExecution job) => Path.Combine(Folder, job.StartedAt.UtcDateTime.ToString(NameTime, CultureInfo.InvariantCulture) + "-" + job.Id.ToString("N") + ".log");

    public async Task<IJobLogWriter?> CreateAsync(JobExecution job, CancellationToken cancellationToken = default)
    {
        try
        {
            long total = (await config.LoadAsync(cancellationToken)).Settings.JobLogs.Megabytes * 1024L * 1024L;
            try { await PruneAsync(cancellationToken); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { Report(error); }
            if (total == 0) return null;
            if (OperatingSystem.IsWindows()) Directory.CreateDirectory(Folder);
            else Directory.CreateDirectory(Folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            string path = PathOf(job);
            var writer = new Writer(this, path, Math.Min(maxLogBytes, total));
            lock (open)
            {
                writer.Open();
                open[path] = writer;
            }
            failed = false;
            return writer;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ConfigException) { Report(error); return null; }
    }

    public async Task<IReadOnlyList<JobLogLine>?> ReadAsync(JobExecution job, CancellationToken cancellationToken = default)
    {
        try
        {
            await using var stream = new FileStream(PathOf(job), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            List<JobLogLine> lines = [];
            while (await reader.ReadLineAsync(cancellationToken) is { } line) lines.Add(JobLogLine.Parse(lines.Count + 1, line));
            return lines;
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { return null; }
    }

    public async Task PruneAsync(CancellationToken cancellationToken = default)
    {
        BuildPaneSettings settings = (await config.LoadAsync(cancellationToken)).Settings;
        int[] days = [.. new[] { settings.JobLogs.Days, settings.HistoryRetentionDays }.Where(value => value > 0)];
        DateTimeOffset oldest = days.Length == 0 ? DateTimeOffset.MinValue : time.GetUtcNow().AddDays(-Math.Min(days.Min(), 36500));
        long left = settings.JobLogs.Megabytes * 1024L * 1024L;
        if (!Directory.Exists(Folder)) return;
        lock (open)
        {
            foreach (FileInfo file in new DirectoryInfo(Folder).EnumerateFiles("*.log").OrderByDescending(file => file.Name, StringComparer.Ordinal).ToArray())
            {
                if (!DateTimeOffset.TryParseExact(file.Name.Split('-')[0], NameTime, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out DateTimeOffset started)) continue;
                // Someone can have it open, or have deleted it. It is looked at again the next time.
                try
                {
                    // Windows lists an open file with an old size.
                    file.Refresh();
                    left -= file.Length;
                    if (open.TryGetValue(file.FullName, out Writer? writer) && !writer.CloseIfIdle(Now - Idle)) continue;
                    if (left < 0 || started < oldest) file.Delete();
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            }
        }
    }

    private void Report(Exception error)
    {
        if (failed) return;
        failed = true;
        log.Publish(null, LogSource.BuildPane, LogSeverity.Warning, "Full job logs could not be written or cleaned up: " + error.Message);
    }

    private sealed class Writer(JobLogStore store, string path, long limit) : IJobLogWriter
    {
        private const int MaxLine = 64 * 1024;
        private long headEnd;
        private long lines;
        private long headLines;
        private bool broken;
        private FileStream? stream;
        private DateTimeOffset written = store.Now;
        private readonly object gate = new();

        internal void Open()
        {
            // Appends when it was closed in between.
            var options = new FileStreamOptions { Mode = FileMode.OpenOrCreate, Access = FileAccess.ReadWrite, Share = FileShare.Read | FileShare.Delete, BufferSize = 0 };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            stream = new(path, options);
            if (stream.Length < headEnd) headEnd = headLines = lines = 0;
            stream.Seek(0, SeekOrigin.End);
        }

        internal bool CloseIfIdle(DateTimeOffset since)
        {
            lock (gate)
            {
                if (written > since) return false;
                stream?.Dispose();
                stream = null;
                return true;
            }
        }

        public void Write(DateTimeOffset time, string line)
        {
            lock (gate) WriteLine(time, line);
        }

        private void WriteLine(DateTimeOffset time, string line)
        {
            if (broken) return;
            try
            {
                if (stream is null) Open();
                written = store.Now;
                if (line.Length > MaxLine) line = line[..(char.IsHighSurrogate(line[MaxLine - 1]) ? MaxLine - 1 : MaxLine)] + "...";
                stream!.Write(Encoding.UTF8.GetBytes(time.UtcDateTime.ToString(JobLogLine.TimeFormat, CultureInfo.InvariantCulture) + " " + line + "\n"));
                lines++;
                if (stream.Position <= limit / 4) (headEnd, headLines) = (stream.Position, lines);
                if (stream.Position > limit) Shorten();
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                // A full disk, for example. The job goes on without its log.
                broken = true;
                store.Report(error);
            }
        }

        /// <summary>Keeps the first quarter and the newest quarter, because a failure is usually at the end.</summary>
        private void Shorten()
        {
            byte[] tail = new byte[limit / 4];
            stream!.Position = stream.Length - tail.Length;
            stream.ReadExactly(tail);
            ReadOnlySpan<byte> kept = tail.AsSpan(tail.IndexOf((byte)'\n') + 1);
            long dropped = lines - headLines - kept.Count((byte)'\n');
            stream.Position = headEnd;
            stream.Write(Encoding.UTF8.GetBytes(FormattableString.Invariant($"[BuildPane left out {dropped} lines here, because the log is very long]\n")));
            stream.Write(kept);
            stream.SetLength(stream.Position);
        }

        public void Dispose()
        {
            lock (gate)
            {
                broken = true;
                try { stream?.Dispose(); }
                catch (IOException) { }
            }
            lock (store.open) store.open.Remove(path);
        }
    }
}
