using BuildPane.Cli.Dashboard;
using BuildPane.Cli.Commands;
using BuildPane.Cli.Doctor;
using BuildPane.Cli.Doctor.Checks;
using BuildPane.Cli.Mcp;
using BuildPane.Core.Abstractions;
using BuildPane.Core.Configuration;
using BuildPane.Core.History;
using BuildPane.Core.Logging;
using BuildPane.Core.Models;
using BuildPane.Core.Redaction;
using BuildPane.Platform.Ipc;
using BuildPane.Platform.Metrics;
using BuildPane.Platform.Notifications;
using BuildPane.Platform.Power;
using BuildPane.Platform.Processes;
using BuildPane.Platform.Startup;
using BuildPane.Runner.Builds;
using BuildPane.Runner.Diagnostics;
using BuildPane.Runner.Distribution;
using BuildPane.Runner.GitHub;
using BuildPane.Runner.Hooks;
using BuildPane.Runner.Processes;
using BuildPane.Runner.Provisioning;
using BuildPane.Runner.Registration;
using BuildPane.Runner.Supervision;
using Microsoft.Extensions.DependencyInjection;
using Spectre.Console;

namespace BuildPane.Cli.Composition;

public static class ServiceRegistration
{
    public static IServiceCollection AddBuildPane(this IServiceCollection services)
    {
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<IAnsiConsole>(_ => AnsiConsole.Console);
        services.AddSingleton<IAppPaths>(_ => new AppPaths());
        services.AddSingleton<IConfigStore, JsonConfigStore>();
        services.AddSingleton<ISecretRedactor, SecretRedactor>();
        services.AddSingleton<ILogHub>(sp => new LogHub(sp.GetRequiredService<ISecretRedactor>(), sp.GetRequiredService<TimeProvider>(),
            logPath: Path.Combine(sp.GetRequiredService<IAppPaths>().LogsDirectory, "daemon.log"),
            // One long build must not push out what BuildPane has to say.
            jobLogPath: Path.Combine(sp.GetRequiredService<IAppPaths>().LogsDirectory, "jobs.log")));
        services.AddSingleton<IRunHistoryStore, SqliteRunHistoryStore>();
        services.AddSingleton<IJobLogStore>(sp => new JobLogStore(sp.GetRequiredService<IAppPaths>(), sp.GetRequiredService<IConfigStore>(), sp.GetRequiredService<ILogHub>(), sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton<IMinutesEstimator>(_ => new MinutesEstimator());
        services.AddSingleton<IProcessRunner, ProcessRunner>();
        services.AddSingleton<HttpClient>(_ => new HttpClient { Timeout = TimeSpan.FromSeconds(30) });
        services.AddSingleton<IGitHubClient, GitHubClient>();
        services.AddSingleton<RerunService>();
        services.AddSingleton<GitHubBuildsClient>();
        services.AddSingleton<IBuildsClient>(sp => sp.GetRequiredService<GitHubBuildsClient>());
        services.AddSingleton<IWorkflowsClient>(sp => sp.GetRequiredService<GitHubBuildsClient>());
        services.AddSingleton<IRepositoryDiscovery, RepositoryDiscovery>();
        services.AddSingleton<RunnerBatch>();
        services.AddSingleton<BuildsMonitor>(sp => new(sp.GetRequiredService<IBuildsClient>(), BuildTargets.Loader(
            sp.GetRequiredService<IConfigStore>(), sp.GetRequiredService<IRunHistoryStore>(), sp.GetRequiredService<IAppPaths>()), sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton<BrowserLauncher>(sp => new(sp.GetRequiredService<IProcessRunner>()));
        services.AddSingleton<BuildsAccess>();
        services.AddSingleton<StatusReader>();
        services.AddSingleton<McpTools>();
        services.AddSingleton<IUpdateChecker, UpdateChecker>();
        services.AddSingleton<IRunnerDownloader, RunnerDownloader>();
        services.AddSingleton<RunnerSupportReader>();
        services.AddSingleton<IRunnerRegistrar, RunnerRegistrar>();
        services.AddSingleton<IHookManager, HookManager>();
        services.AddSingleton<IHookEventReader, HookEventReader>();
        services.AddSingleton<IDiagnosticsParser, DiagnosticsParser>();
        services.AddSingleton<IDiagnosticsTailer, DiagnosticsTailer>();
        services.AddSingleton<ISupervisorLock, SupervisorLock>();
        services.AddSingleton<SupervisorServices>();
        services.AddSingleton<IRunnerFleet, RunnerFleet>();
        services.AddSingleton<IRunnerManager, RunnerManager>();
        services.AddSingleton<IRunnerImporter, RunnerImporter>();
        services.AddSingleton<RunnerCleaner>();
        services.AddSingleton<IHostMetricsProvider, HostMetricsProvider>();
        services.AddSingleton<IProcessSampler, ProcessSampler>();
        services.AddSingleton<IProcessControl, ProcessControl>();
        services.AddSingleton<JobProcesses>();
        services.AddSingleton<IRunnerBridge>(sp => new RunnerBridge(sp.GetRequiredService<IAppPaths>(), ApplicationVersion.Value, sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton<IMachineConnector>(sp => new MachineConnector(sp.GetRequiredService<IProcessRunner>(), ApplicationVersion.Value, sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton<LaunchCommand>(_ => ApplicationVersion.Launch());
        services.AddSingleton<IStartupManager>(sp => StartupManagerFactory.Create(sp.GetRequiredService<IProcessRunner>(), sp.GetRequiredService<IAppPaths>(),
            sp.GetRequiredService<LaunchCommand>(), sp.GetRequiredService<ISupervisorLock>()));
        services.AddSingleton<LocalDashboardSource>(sp => LocalDashboardSource.FromConfigStore(sp.GetRequiredService<IRunnerFleet>(), sp.GetRequiredService<IHostMetricsProvider>(),
            sp.GetRequiredService<IRunHistoryStore>(), sp.GetRequiredService<ILogHub>(),
            sp.GetRequiredService<IConfigStore>(), ApplicationVersion.Value, sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<IRunnerDownloader>(), sp.GetRequiredService<IAppPaths>(), sp.GetRequiredService<IProcessSampler>(), sp.GetRequiredService<JobProcesses>(), sp.GetRequiredService<RunnerSupportReader>(), sp.GetRequiredService<IKeepAwake>(), sp.GetRequiredService<AutoCleanup>(), sp.GetRequiredService<IJobLogStore>(), sp.GetRequiredService<JobLimiter>()));
        services.AddSingleton<IProcessLimiter, ProcessLimiter>();
        services.AddSingleton<JobLimiter>();
        services.AddSingleton<IDesktopNotifications>(sp => new DesktopNotifications(sp.GetRequiredService<IProcessRunner>()));
        services.AddSingleton<IKeepAwake, KeepAwake>();
        services.AddSingleton<IPowerReader, PowerReader>();
        services.AddSingleton<AutoCleanup>(sp => new(sp.GetRequiredService<IRunnerFleet>(), sp.GetRequiredService<IConfigStore>(), sp.GetRequiredService<ISupervisorLock>(),
            sp.GetRequiredService<ILogHub>(), sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton<DesktopNotifier>();
        services.AddSingleton<SupervisionHost>();
        services.AddSingleton<ShutdownSignals>();
        services.AddSingleton<DaemonLauncher>();
        services.AddSingleton<IKeyReader, ConsoleKeyReader>();
        services.AddSingleton<CommandOutput>();
        services.AddSingleton<DoctorRunner>();
        services.AddSingleton<IDoctorCheck, RunnerChecks>();
        services.AddSingleton<IDoctorCheck, RunnerSupportChecks>();
        services.AddSingleton<IDoctorCheck, GitHubChecks>();
        services.AddSingleton<IDoctorCheck, HookChecks>();
        services.AddSingleton<IDoctorCheck, DiskChecks>();
        services.AddSingleton<IDoctorCheck, WorkFolderChecks>();
        services.AddSingleton<IDoctorCheck, StartupChecks>();
        services.AddSingleton<IDoctorCheck, SocketPathChecks>();
        services.AddSingleton<IDoctorCheck, NotificationChecks>();
        services.AddSingleton<IDoctorCheck, JobLimitChecks>();
        services.AddSingleton<IDoctorCheck, LogChecks>();
        return services;
    }
}
