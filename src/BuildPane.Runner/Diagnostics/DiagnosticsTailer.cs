using System.Runtime.CompilerServices;
using System.Text;
using BuildPane.Core.Abstractions;
using BuildPane.Core.Models;

namespace BuildPane.Runner.Diagnostics;

public sealed class DiagnosticsTailer(IDiagnosticsParser parser, TimeProvider time) : IDiagnosticsTailer
{
    private readonly Dictionary<string, HashSet<string>> used = new(StringComparer.Ordinal);
    private readonly object gate = new();

    public async IAsyncEnumerable<RunnerSignal> TailAsync(string runnerDirectory, DateTimeOffset jobStartedAt, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        string diag = Path.Combine(runnerDirectory, "_diag");
        string? worker = null;
        HashSet<string> seen;
        lock (gate)
        {
            if (!used.TryGetValue(Path.GetFullPath(runnerDirectory), out seen!))
                used[Path.GetFullPath(runnerDirectory)] = seen = new(StringComparer.Ordinal);
        }
        long position = 0;
        Guid? jobId = null;
        IWorkerLogParser workerParser = parser.CreateWorkerLogParser();
        Dictionary<string, long> pages = new(StringComparer.Ordinal);
        using PeriodicTimer timer = new(TimeSpan.FromMilliseconds(250), time);
        bool drained = false;
        while (!drained)
        {
            if (cancellationToken.IsCancellationRequested) drained = true;
            if (Directory.Exists(diag))
            {
                if (worker is null)
                {
                    lock (gate)
                        worker = Directory.EnumerateFiles(diag, "Worker_*.log")
                            .Where(path => File.GetLastWriteTimeUtc(path) >= jobStartedAt.UtcDateTime.AddSeconds(-2) && !seen.Contains(path))
                            .OrderByDescending(File.GetLastWriteTimeUtc).ThenByDescending(File.GetCreationTimeUtc).ThenBy(path => path, StringComparer.Ordinal).FirstOrDefault();
                    if (worker is not null) lock (gate) seen.Add(worker);
                }
                if (worker is not null)
                {
                    (string[] lines, long end) = Read(worker, position);
                    position = end;
                    foreach (string line in lines)
                        foreach (RunnerSignal signal in workerParser.Parse(line))
                        {
                            if (signal is WorkerJobIdSignal found) jobId = found.JobId;
                            yield return signal;
                        }
                }
                string pageDirectory = Path.Combine(diag, "pages");
                if (jobId is not null && Directory.Exists(pageDirectory))
                    foreach (string page in Directory.EnumerateFiles(pageDirectory, $"*_{jobId:N}_*.log").Concat(Directory.EnumerateFiles(pageDirectory, $"*_{jobId:D}_*.log")).Distinct(StringComparer.Ordinal)
                        // Short steps can all be new at once.
                        .OrderBy(File.GetCreationTimeUtc).ThenBy(path => path, StringComparer.Ordinal))
                    {
                        (string[] lines, long end) = Read(page, pages.GetValueOrDefault(page));
                        pages[page] = end;
                        foreach (string line in lines)
                        {
                            LogSeverity severity = line.Contains("##[error]", StringComparison.OrdinalIgnoreCase) ? LogSeverity.Error :
                                line.Contains("##[warning]", StringComparison.OrdinalIgnoreCase) ? LogSeverity.Warning : LogSeverity.Info;
                            (DateTimeOffset? timestamp, string text) = DiagnosticsParser.StepOutput(line);
                            yield return new StepOutputSignal(timestamp, severity, text);
                        }
                    }
            }
            if (drained) yield break;
            try { if (!await timer.WaitForNextTickAsync(cancellationToken)) yield break; }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        }
    }

    private static (string[] Lines, long Position) Read(string path, long position)
    {
        try
        {
            using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length < position) position = 0;
            stream.Position = position;
            using var bytes = new MemoryStream();
            stream.CopyTo(bytes);
            byte[] data = bytes.ToArray();
            int end = Array.LastIndexOf(data, (byte)'\n');
            if (end < 0) return ([], position);
            string text = Encoding.UTF8.GetString(data, 0, end);
            if (position == 0 && text.StartsWith('\uFEFF')) text = text[1..];
            return (text.Split('\n').Select(line => line.TrimEnd('\r')).ToArray(), position + end + 1);
        }
        catch (IOException) { return ([], position); }
        catch (UnauthorizedAccessException) { return ([], position); }
    }
}
