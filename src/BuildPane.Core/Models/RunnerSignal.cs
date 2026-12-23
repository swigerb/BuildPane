namespace BuildPane.Core.Models;

/// <summary>
/// A fact parsed from runner output or diagnostics. Text is raw: it must pass through <c>ILogHub</c> or
/// <c>ISecretRedactor</c> before it is stored, shown or sent.
/// </summary>
/// <param name="Timestamp">Null when the line carried no timestamp; use the time it was read.</param>
public abstract record RunnerSignal(DateTimeOffset? Timestamp);

public sealed record RunnerVersionSignal(DateTimeOffset? Timestamp, string Version) : RunnerSignal(Timestamp);

public sealed record ListeningSignal(DateTimeOffset? Timestamp) : RunnerSignal(Timestamp);

public sealed record ConnectionLostSignal(DateTimeOffset? Timestamp, string Message) : RunnerSignal(Timestamp);

public sealed record ReconnectedSignal(DateTimeOffset? Timestamp) : RunnerSignal(Timestamp);

/// <summary>GitHub no longer knows this runner; it must be registered again.</summary>
public sealed record RegistrationLostSignal(DateTimeOffset? Timestamp, string Message) : RunnerSignal(Timestamp);

public sealed record JobStartedSignal(DateTimeOffset? Timestamp, string JobName) : RunnerSignal(Timestamp);

/// <summary>The listener's result line, which is authoritative.</summary>
public sealed record JobCompletedSignal(DateTimeOffset? Timestamp, string JobName, JobResult Result) : RunnerSignal(Timestamp);

public sealed record SelfUpdateSignal(DateTimeOffset? Timestamp, string Message) : RunnerSignal(Timestamp);

/// <summary>From the worker log; names the job log under <c>_diag/pages</c>.</summary>
public sealed record WorkerJobIdSignal(DateTimeOffset? Timestamp, Guid JobId) : RunnerSignal(Timestamp);

/// <summary>From the worker log; used only when no <see cref="JobCompletedSignal"/> arrives.</summary>
public sealed record WorkerJobResultSignal(DateTimeOffset? Timestamp, JobResult Result) : RunnerSignal(Timestamp);

public sealed record StepStartedSignal(DateTimeOffset? Timestamp, int Number, string Name) : RunnerSignal(Timestamp);

public sealed record StepCompletedSignal(DateTimeOffset? Timestamp, int Number, string Name, StepStatus Status) : RunnerSignal(Timestamp);

/// <summary>A line of step output, including <c>##[error]</c> and <c>##[warning]</c> annotations.</summary>
public sealed record StepOutputSignal(DateTimeOffset? Timestamp, LogSeverity Severity, string Text) : RunnerSignal(Timestamp);
