using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using BuildPane.Core.Abstractions;
using ProcessOutputLine = BuildPane.Core.Abstractions.ProcessOutputLine;

namespace BuildPane.Runner.Processes;

internal sealed class ManagedProcess : IManagedProcess
{
    private readonly Process process;
    private readonly StreamReader stdout;
    private readonly StreamReader stderr;
    private readonly Channel<ProcessOutputLine> output = Channel.CreateUnbounded<ProcessOutputLine>(new() { SingleReader = true, SingleWriter = false });
    private readonly Task completion;
    private int read;

    internal ManagedProcess(ProcessSpec spec)
    {
        ProcessStartInfo info = ProcessRunner.Info(spec);
        info.RedirectStandardOutput = true;
        info.RedirectStandardError = true;
        info.RedirectStandardInput = true;
        if (OperatingSystem.IsWindows())
        {
            info.CreateNoWindow = false;
            (process, stdout, stderr) = ConsoleInterrupt.Start(info, spec);
        }
        else
        {
            info.ArgumentList.Insert(0, spec.FileName);
            info.FileName = "setsid";
            process = new Process { StartInfo = info };
            process.Start();
            stdout = process.StandardOutput;
            stderr = process.StandardError;
            process.StandardInput.Close();
        }
        completion = CompleteAsync();
    }

    public int Id => process.Id;
    public Task<int> Completion => GetExitAsync();

    public async IAsyncEnumerable<ProcessOutputLine> ReadOutputAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        if (Interlocked.Exchange(ref read, 1) != 0) throw new InvalidOperationException("Output can be read once.");
        await foreach (ProcessOutputLine line in output.Reader.ReadAllAsync(cancellationToken)) yield return line;
    }

    public bool Interrupt()
    {
        if (process.HasExited) return false;
        if (OperatingSystem.IsWindows()) return ConsoleInterrupt.Interrupt(process.Id);
        return ConsoleInterrupt.Signal(process.Id);
    }

    public void KillTree()
    {
        if (!process.HasExited) process.Kill(true);
    }

    public async ValueTask DisposeAsync()
    {
        KillTree();
        await completion;
        stdout.Dispose();
        stderr.Dispose();
        process.Dispose();
    }

    private async Task<int> GetExitAsync() { await completion; return process.ExitCode; }

    private async Task CompleteAsync()
    {
        Task outputTask = ReadAsync(stdout, false);
        Task errorTask = ReadAsync(stderr, true);
        await process.WaitForExitAsync();
        await Task.WhenAll(outputTask, errorTask);
        output.Writer.TryComplete();
    }

    private async Task ReadAsync(StreamReader reader, bool error)
    {
        while (await reader.ReadLineAsync() is string line) output.Writer.TryWrite(new(line, error));
    }
}
