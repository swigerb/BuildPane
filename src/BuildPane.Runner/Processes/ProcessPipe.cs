using System.Diagnostics;
using System.Text;
using BuildPane.Core.Abstractions;

namespace BuildPane.Runner.Processes;

internal sealed class ProcessPipe : IProcessPipe
{
    private const int MaxError = 4096;
    private readonly Process process;

    internal ProcessPipe(ProcessSpec spec)
    {
        ProcessStartInfo info = ProcessRunner.Info(spec);
        info.RedirectStandardInput = info.RedirectStandardOutput = info.RedirectStandardError = true;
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
        char[] buffer = new char[1024];
        try
        {
            while (await process.StandardError.ReadAsync(buffer) is > 0 and var count)
            {
                error.Append(buffer, 0, count);
                if (error.Length > MaxError) error.Remove(0, error.Length - MaxError);
            }
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException) { }
        await process.WaitForExitAsync();
        return (process.ExitCode, error.ToString());
    }

    public async ValueTask DisposeAsync()
    {
        try { if (!process.HasExited) process.Kill(true); }
        catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception or AggregateException) { }
        // Something that ssh left running could keep standard error open, so there is a limit.
        try { await Completion.WaitAsync(TimeSpan.FromSeconds(2)); }
        catch (TimeoutException) { }
        process.Dispose();
    }
}
