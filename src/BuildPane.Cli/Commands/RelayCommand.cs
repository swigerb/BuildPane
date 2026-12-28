using BuildPane.Cli.Composition;
using BuildPane.Core.Abstractions;

namespace BuildPane.Cli.Commands;

public sealed class RelaySettings : GlobalSettings;

/// <summary>The far end of a connection to another machine. Standard output carries the daemon's protocol only.</summary>
public sealed class RelayCommand(CommandOutput output, IRunnerBridge bridge) : BuildPaneCommand<RelaySettings>(output)
{
    protected override async Task<int> RunAsync(RelaySettings settings, CancellationToken cancellationToken)
    {
        if (!Output.InputRedirected) Output.ErrorLine("This command is started by 'buildpane watch' on another machine. Press Ctrl+C to exit.");
        // Not disposed: a read that is still waiting would hold that up. The process ends right after.
        Stream standardInput = Console.OpenStandardInput();
        Stream standardOutput = Console.OpenStandardOutput();
        return await bridge.RelayAsync(standardInput, standardOutput, cancellationToken) ? 0 : 1;
    }
}
