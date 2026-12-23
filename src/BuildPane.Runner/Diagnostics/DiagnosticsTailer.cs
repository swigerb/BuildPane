using System.Runtime.CompilerServices;
using System.Text;
using BuildPane.Core.Abstractions;
using BuildPane.Core.Models;

namespace BuildPane.Runner.Diagnostics;

public sealed class DiagnosticsTailer(IDiagnosticsParser parser, TimeProvider time) : IDiagnosticsTailer
{
    public async IAsyncEnumerable<RunnerSignal> TailAsync(string runnerDirectory, DateTimeOffset jobStartedAt, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        string diag = Path.Combine(runnerDirectory, "_diag");
        string? worker = null;
        long position = 0;
        Guid? jobId = null;
        IWorkerLogParser workerParser = parser.CreateWorkerLogParser();
        Dictionary<string, long> pages = new(StringComparer.Ordinal);
        using PeriodicTimer timer = new(TimeSpan.FromMilliseconds(250), time);
        while (!cancellationToken.IsCancellationRequested)
        {
            if (Directory.Exists(diag))
            {
                worker ??= Directory.EnumerateFiles(diag, "Worker_*.log").Where(path => File.GetLastWriteTimeUtc(path) >= jobStartedAt.UtcDateTime.AddSeconds(-2))
                    .OrderBy(File.GetCreationTimeUtc).FirstOrDefault();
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
                    foreach (string page in Directory.EnumerateFiles(pageDirectory, $"*_{jobId:N}_*.log").Concat(Directory.EnumerateFiles(pageDirectory, $"*_{jobId:D}_*.log")).Distinct(StringComparer.Ordinal))
                    {
                        (string[] lines, long end) = Read(page, pages.GetValueOrDefault(page));
                        pages[page] = end;
                        foreach (string line in lines)
                        {
                            LogSeverity severity = line.Contains("##[error]", StringComparison.OrdinalIgnoreCase) ? LogSeverity.Error :
                                line.Contains("##[warning]", StringComparison.OrdinalIgnoreCase) ? LogSeverity.Warning : LogSeverity.Info;
                            yield return new StepOutputSignal(DiagnosticsParser.Timestamp(line), severity, line);
                        }
                    }
            }
            if (!await timer.WaitForNextTickAsync(cancellationToken)) yield break;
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
            return (text.Split('\n').Select(line => line.TrimEnd('\r')).ToArray(), position + end + 1);
        }
        catch (IOException) { return ([], position); }
        catch (UnauthorizedAccessException) { return ([], position); }
    }
}
