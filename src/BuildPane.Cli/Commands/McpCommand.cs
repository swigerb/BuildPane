using BuildPane.Cli.Composition;
using BuildPane.Cli.Mcp;
using ModelContextProtocol.Server;
using Spectre.Console.Cli;

namespace BuildPane.Cli.Commands;

public sealed class McpSettings : CommandSettings;

/// <summary>Serves one assistant until it closes standard input. Standard output carries protocol messages only.</summary>
public sealed class McpCommand(CommandOutput output, McpTools tools) : BuildPaneCommand<McpSettings>(output)
{
    protected override async Task<int> RunAsync(McpSettings settings, CancellationToken cancellationToken)
    {
        if (!Output.InputRedirected) Output.ErrorLine("Waiting for an AI assistant on standard input. Add 'buildpane mcp' to your assistant instead of running it yourself; press Ctrl+C to exit.");
        TextWriter standardOutput = Console.Out;
        // The transport opens the stream itself, so anything written through Console goes to standard error.
        Console.SetOut(Console.Error);
        try
        {
            McpServerOptions options = await tools.CreateOptionsAsync(cancellationToken);
            await using var transport = new StdioServerTransport(options);
            await using var server = McpServer.Create(transport, options);
            await server.RunAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        finally { Console.SetOut(standardOutput); }
        return 0;
    }
}
