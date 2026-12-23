using BuildPane.Core.Abstractions;

namespace BuildPane.Runner.Supervision;

public sealed record SupervisorServices(IProcessRunner Processes, IDiagnosticsParser Parser, IDiagnosticsTailer Tailer, IHookEventReader HookEvents,
    IRunnerRegistrar Registrar, IGitHubClient GitHub, IRunHistoryStore History, IMinutesEstimator Minutes, ILogHub Log, ISecretRedactor Redactor,
    ISupervisorLock Lock, IAppPaths Paths, TimeProvider Time);
