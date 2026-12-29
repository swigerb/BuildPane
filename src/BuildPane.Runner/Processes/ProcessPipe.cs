using System.Diagnostics;
using System.Text;
using BuildPane.Core.Abstractions;

namespace BuildPane.Runner.Processes;

internal sealed class ProcessPipe : IProcessPipe
{
    private const int MaxError = 4096;
    private readonly Process process;
    private int disposed;

    internal ProcessPipe(ProcessSpec spec)
    {
        ProcessStartInfo info = ProcessRunner.Info(spec);
        info.RedirectStandardInput = info.RedirectStandardOutput = info.RedirectStandardError = true;
        if (spec.OwnSession && !OperatingSystem.IsWindows()) info.StartDetached = true;
        process = new Process { StartInfo = info };
        try { process.Start(); }
        catch { process.Dispose(); throw; }
        Input = process.StandardInput.BaseStream;
        Output = process.StandardOutput.BaseStream;
        Completion = CompleteAsync();
    }

    public Stream Input { get; }
    public Stream Output { get; }
    public Task<(int ExitCode, string Error)> Completion { get; }

    private async Task<(int, string)> CompleteAsync()
    {
        var error = new StringBuilder();
        Task reading = ReadErrorAsync(error);
        await process.WaitForExitAsync();
        // Something that ssh left running can keep standard error open. What matters was written before the exit.
        try { await reading.WaitAsync(TimeSpan.FromSeconds(1)); }
        catch (TimeoutException) { }
        lock (error) return (process.ExitCode, error.ToString());
    }

    private async Task ReadErrorAsync(StringBuilder error)
    {
        char[] buffer = new char[1024];
        try
        {
            while (await process.StandardError.ReadAsync(buffer) is > 0 and var count)
            {
                lock (error)
                {
                    error.Append(buffer, 0, count);
                    if (error.Length > MaxError) error.Remove(0, error.Length - MaxError);
                }
            }
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException or OperationCanceledException) { }
    }

    private void Close()
    {
        // Disposing the process leaves these open, because they were handed out.
        foreach (IDisposable stream in new IDisposable[] { Input, Output, process.StandardError })
        {
            try { stream.Dispose(); }
            catch (IOException) { }
        }
        process.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        try { if (!process.HasExited) process.Kill(true); }
        catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception or AggregateException) { }
        // The completion still needs the process, also when a kill takes longer than anyone wants to wait.
        Task disposing = Completion.ContinueWith(_ => Close(), CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
        try { await disposing.WaitAsync(TimeSpan.FromSeconds(2)); }
        catch (TimeoutException) { }
    }
}
