using System.Collections.Concurrent;
using BuildPane.Core.Abstractions;
using BuildPane.Core.Models;

namespace BuildPane.Runner.Supervision;

public sealed record SupervisorServices(IProcessRunner Processes, IDiagnosticsParser Parser, IDiagnosticsTailer Tailer, IHookEventReader HookEvents,
    IRunnerRegistrar Registrar, IGitHubClient GitHub, IRunHistoryStore History, IMinutesEstimator Minutes, ILogHub Log, ISecretRedactor Redactor,
    ISupervisorLock Lock, IAppPaths Paths, TimeProvider Time)
{
    private readonly ConcurrentDictionary<(string Repository, string Url), Task<RepositoryVisibility>> visibility = new();

    public async Task<RepositoryVisibility> GetRepositoryVisibilityAsync(string repository, string gitHubUrl)
    {
        var key = (Repository: repository.ToUpperInvariant(), Url: gitHubUrl.TrimEnd('/').ToUpperInvariant());
        RepositoryVisibility result = await visibility.GetOrAdd(key, _ => LookupAsync(repository, gitHubUrl));
        if (result == RepositoryVisibility.Unknown) visibility.TryRemove(key, out _);
        return result;
    }

    private async Task<RepositoryVisibility> LookupAsync(string repository, string gitHubUrl)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            return await Task.Run(() => GitHub.GetVisibilityAsync(repository, gitHubUrl, timeout.Token), timeout.Token).WaitAsync(timeout.Token);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested) { return RepositoryVisibility.Unknown; }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            Log.Publish(null, LogSource.BuildPane, LogSeverity.Warning, "Could not determine repository visibility: " + Redactor.Redact(exception.Message));
            return RepositoryVisibility.Unknown;
        }
    }
}
