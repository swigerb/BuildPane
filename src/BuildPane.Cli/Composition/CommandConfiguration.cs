using BuildPane.Cli.Commands;
using BuildPane.Core.Models;
using BuildPane.Core.Redaction;
using Spectre.Console.Cli;

namespace BuildPane.Cli.Composition;

public static class CommandConfiguration
{
    public static void Configure(IConfigurator config) => Configure(config, []);

    /// <param name="arguments">The command line, to report a mistake in it as JSON when it asks for JSON.</param>
    public static void Configure(IConfigurator config, IReadOnlyList<string> arguments)
    {
        config.SetApplicationName("buildpane");
        config.SetApplicationVersion(ApplicationVersion.Value);
        config.UseStrictParsing();
        config.SetExceptionHandler((error, _) =>
        {
            string message = new SecretRedactor().Redact(error.Message);
            try { Console.Error.WriteLine(arguments.Contains("--json") ? CommandOutput.FailureJson(error is CommandAppException ? ErrorCodes.InvalidArgument : ErrorCodes.Unexpected, message) : message); }
            catch (IOException) { }
            return 1;
        });
        config.AddCommand<WatchCommand>("watch").WithDescription("Watch runners locally or attach to the daemon.");
        config.AddCommand<StartCommand>("start").WithDescription("Ensure the daemon is running.");
        config.AddCommand<InitCommand>("init").WithDescription("Set up a runner interactively or from options.");
        config.AddBranch("runner", branch =>
        {
            branch.SetDescription("Manage configured runners.");
            branch.AddCommand<RunnerAddCommand>("add").WithDescription("Download and register a new GitHub Actions runner.");
            branch.AddCommand<RunnerDiscoverCommand>("discover").WithDescription("Find repositories whose workflows use self-hosted runners.");
            branch.AddCommand<RunnerImportCommand>("import").WithDescription("Take over a runner that is already installed and registered.");
            branch.AddCommand<RunnerListCommand>("list").WithDescription("List configured runners and their registration targets.");
            branch.AddCommand<RunnerRemoveCommand>("remove").WithDescription("Unregister and remove a configured runner.");
            branch.AddCommand<RunnerUpdateCommand>("update").WithDescription("Update a configured runner to the latest release.");
            branch.AddCommand<RunnerPauseCommand>("pause").WithDescription("Drain a runner, or all, and keep it paused until resumed.");
            branch.AddCommand<RunnerResumeCommand>("resume").WithDescription("Resume a paused runner, or all, or cancel a pending pause.");
            branch.AddCommand<RunnerCancelCommand>("cancel").WithDescription("Cancel the job a runner is working on and keep the runner in service.");
        });
        config.AddCommand<DaemonCommand>("daemon").WithDescription("Run the supervisor headlessly.");
        config.AddCommand<StatusCommand>("status").WithDescription("Show daemon, runner and disk status.");
        config.AddCommand<CleanCommand>("clean").WithDescription("Remove stale runner work and diagnostics; tool caches are preserved and supervised runners are skipped.");
        config.AddCommand<BuildsCommand>("builds").WithDescription("List recent and active GitHub Actions runs, on any runner.");
        config.AddBranch("workflow", branch =>
        {
            branch.SetDescription("List and start workflows on GitHub.");
            branch.AddCommand<WorkflowListCommand>("list").WithDescription("List the workflows of a repository that can be started by hand, with their inputs.");
            branch.AddCommand<WorkflowRunCommand>("run").WithDescription("Start a workflow by hand.");
        });
        config.AddCommand<HistoryCommand>("history").WithDescription("Show recent runs.");
        config.AddCommand<LogsCommand>("logs").WithDescription("Show the failed step and redacted logs for a GitHub workflow run.");
        config.AddCommand<RerunCommand>("rerun").WithDescription("Rerun failed jobs in a GitHub workflow run.");
        config.AddCommand<StatsCommand>("stats").WithDescription("Show run statistics and saved minutes.");
        config.AddCommand<McpCommand>("mcp").WithDescription("Serve AI assistants over standard input and output (Model Context Protocol).");
        config.AddCommand<RelayCommand>("relay").WithDescription("Connect a dashboard on another machine to the daemon here. Used by 'watch'; not meant to be run by hand.");
        config.AddBranch("startup", branch =>
        {
            branch.SetDescription("Manage operating-system startup.");
            branch.AddCommand<StartupEnableCommand>("enable").WithDescription("Enable BuildPane at operating-system startup.");
            branch.AddCommand<StartupDisableCommand>("disable").WithDescription("Disable BuildPane at operating-system startup.");
            branch.AddCommand<StartupStatusCommand>("status").WithDescription("Show whether BuildPane starts automatically.");
        });
        config.AddCommand<DoctorCommand>("doctor").WithDescription("Check environment and registration health.");
        config.AddCommand<VersionCommand>("version").WithDescription("Show the version, and whether there is a newer one.");
        config.AddCommand<StopCommand>("stop").WithDescription("Stop the daemon, draining jobs unless forced.");
    }
}
