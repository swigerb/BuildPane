using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using BuildPane.Core.Abstractions;
using BuildPane.Core.Processes;

namespace BuildPane.Runner.Processes;

public sealed class ProcessRunner : IProcessRunner
{
    public async Task<ProcessResult> RunAsync(ProcessSpec spec, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        using var process = new Process { StartInfo = Info(spec) };
        process.StartInfo.RedirectStandardOutput = true;
        process.StartInfo.RedirectStandardError = true;
        process.StartInfo.RedirectStandardInput = true;
        // Windows would read it with the code page of the console, but gh always writes UTF-8.
        if (Path.GetFileNameWithoutExtension(spec.FileName).Equals("gh", StringComparison.OrdinalIgnoreCase))
            process.StartInfo.StandardOutputEncoding = process.StartInfo.StandardErrorEncoding = new System.Text.UTF8Encoding(false);
        process.Start();
        using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        Task<string> output = process.StandardOutput.ReadToEndAsync(deadline.Token);
        Task<string> error = process.StandardError.ReadToEndAsync(deadline.Token);
        if (spec.StandardInput is not null) await process.StandardInput.WriteAsync(spec.StandardInput.AsMemory(), deadline.Token);
        process.StandardInput.Close();
        try { await process.WaitForExitAsync(deadline.Token); }
        catch (OperationCanceledException)
        {
            if (!process.HasExited) process.Kill(true);
            if (!cancellationToken.IsCancellationRequested) throw new TimeoutException("The process exceeded its time limit.");
            throw;
        }
        return new(process.ExitCode, await output, await error);
    }

    public IManagedProcess Start(ProcessSpec spec) => new ManagedProcess(spec);

    public IProcessPipe StartPipe(ProcessSpec spec) => new ProcessPipe(spec);

    public int StartDetached(ProcessSpec spec)
    {
        ProcessStartInfo info = Info(spec);
        info.UseShellExecute = false;
        info.CreateNoWindow = true;
        if (OperatingSystem.IsWindows())
        {
            info.InheritedHandles = [];
            info.RedirectStandardInput = true;
            info.RedirectStandardOutput = true;
            info.RedirectStandardError = true;
        }
        if (!OperatingSystem.IsWindows()) info.StartDetached = true;
        using var process = new Process { StartInfo = info };
        process.Start();
        if (OperatingSystem.IsWindows())
        {
            process.StandardInput.Close();
            process.StandardOutput.Close();
            process.StandardError.Close();
        }
        return process.Id;
    }

    internal static ProcessStartInfo Info(ProcessSpec spec)
    {
        var info = new ProcessStartInfo(ProgramPath.Resolve(spec.FileName)) { UseShellExecute = false, CreateNoWindow = true };
        if (spec.WorkingDirectory is not null) info.WorkingDirectory = spec.WorkingDirectory;
        foreach (string value in spec.Arguments) info.ArgumentList.Add(value);
        foreach (var pair in spec.Environment)
        {
            if (pair.Value is null) info.Environment.Remove(pair.Key);
            else info.Environment[pair.Key] = pair.Value;
        }
        return info;
    }
}
