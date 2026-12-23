using BuildPane.Cli.Commands;
using BuildPane.Core.Models;
using Spectre.Console.Cli;

namespace BuildPane.Cli.Composition;

public static class CommandConfiguration
{
    public static void Configure(IConfigurator config)
    {
        config.SetApplicationName("buildpane");
        config.SetApplicationVersion(ApplicationVersion.Value);
        config.SetExceptionHandler((error, _) =>
        {
            Console.Error.WriteLine(error.Message);
            return 1;
        });
        config.AddCommand<WatchCommand>("watch").WithDescription("Watch runners locally or attach to the daemon.");
        config.AddCommand<StartCommand>("start").WithDescription("Ensure the daemon is running.");
        config.AddCommand<InitCommand>("init").WithDescription("Set up a runner interactively or from options.");
        config.AddBranch("runner", branch =>
        {
            branch.SetDescription("Manage configured runners.");
            branch.AddCommand<RunnerAddCommand>("add");
            branch.AddCommand<RunnerListCommand>("list");
            branch.AddCommand<RunnerRemoveCommand>("remove");
            branch.AddCommand<RunnerUpdateCommand>("update");
        });
        config.AddCommand<DaemonCommand>("daemon").WithDescription("Run the supervisor headlessly.");
        config.AddCommand<StatusCommand>("status").WithDescription("Show daemon, runner and disk status.");
        config.AddCommand<HistoryCommand>("history").WithDescription("Show recent runs.");
        config.AddCommand<StatsCommand>("stats").WithDescription("Show run statistics and saved minutes.");
        config.AddBranch("startup", branch =>
        {
            branch.SetDescription("Manage operating-system startup.");
            branch.AddCommand<StartupEnableCommand>("enable");
            branch.AddCommand<StartupDisableCommand>("disable");
            branch.AddCommand<StartupStatusCommand>("status");
        });
        config.AddCommand<DoctorCommand>("doctor").WithDescription("Check environment and registration health.");
        config.AddCommand<StopCommand>("stop").WithDescription("Stop the daemon, draining jobs unless forced.");
    }
}
