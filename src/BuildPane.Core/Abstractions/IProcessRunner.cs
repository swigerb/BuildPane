namespace BuildPane.Core.Abstractions;

/// <summary>Starts processes without a shell; arguments are passed as a list, never as one string.</summary>
public interface IProcessRunner
{
    /// <summary>
    /// Runs a short command to completion and captures its output. A nonzero exit code is a normal result.
    /// Cancellation and timeout kill the process tree.
    /// </summary>
    /// <exception cref="TimeoutException">The process ran longer than <paramref name="timeout"/>.</exception>
    /// <exception cref="System.ComponentModel.Win32Exception">The executable is missing or cannot be started.</exception>
    Task<ProcessResult> RunAsync(ProcessSpec spec, TimeSpan timeout, CancellationToken cancellationToken = default);

    /// <summary>
    /// Starts a long-running child that is shielded from this terminal's Ctrl+C and can be interrupted on its own.
    /// </summary>
    IManagedProcess Start(ProcessSpec spec);

    /// <summary>Starts a long-running child to exchange bytes with over its standard input and output.</summary>
    /// <exception cref="System.ComponentModel.Win32Exception">The executable is missing or cannot be started.</exception>
    IProcessPipe StartPipe(ProcessSpec spec) => throw new NotSupportedException();

    /// <summary>
    /// Starts a windowless process that outlives this one, and returns its id. On Windows it gets a hidden console of
    /// its own, which it needs in order to interrupt its own children.
    /// </summary>
    int StartDetached(ProcessSpec spec);
}

public sealed record ProcessSpec(string FileName, IReadOnlyList<string> Arguments)
{
    public string? WorkingDirectory { get; init; }

    /// <summary>Changes to the inherited environment; a null value removes the variable.</summary>
    public IReadOnlyDictionary<string, string?> Environment { get; init; } = new Dictionary<string, string?>();

    /// <summary>Written to standard input, which is then closed. Null closes it immediately.</summary>
    public string? StandardInput { get; init; }

    /// <summary>For <see cref="IProcessRunner.StartPipe"/> on Unix: shield it from this terminal's Ctrl+C. It then has no terminal to ask anything on.</summary>
    public bool OwnSession { get; init; }

    /// <summary>Leaves out arguments and environment, which can hold secrets.</summary>
    public override string ToString() => $"ProcessSpec {{ FileName = {FileName} }}";
}

/// <summary>Output is raw and may contain secrets.</summary>
public sealed record ProcessResult(int ExitCode, string StandardOutput, string StandardError)
{
    public override string ToString() => $"ProcessResult {{ ExitCode = {ExitCode} }}";
}

public readonly record struct ProcessOutputLine(string Text, bool IsError);

/// <summary>Disposing kills the process tree if it is still running.</summary>
public interface IProcessPipe : IAsyncDisposable
{
    Stream Input { get; }
    Stream Output { get; }

    /// <summary>Completes with the exit code and the end of standard error, which is raw.</summary>
    Task<(int ExitCode, string Error)> Completion { get; }
}

/// <summary>Disposing kills the process tree if it is still running.</summary>
public interface IManagedProcess : IAsyncDisposable
{
    int Id { get; }

    /// <summary>Completes with the exit code.</summary>
    Task<int> Completion { get; }

    /// <summary>Raw lines until both streams close. Can be enumerated once.</summary>
    IAsyncEnumerable<ProcessOutputLine> ReadOutputAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Sends Ctrl+Break to the process group on Windows, or SIGINT to the process alone on Unix. The runner reacts by
    /// canceling its active job, so call this only when it is idle or when canceling is intended.
    /// </summary>
    /// <returns>False when the process has already exited.</returns>
    bool Interrupt();

    void KillTree();
}
