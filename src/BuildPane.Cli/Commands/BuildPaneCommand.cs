using BuildPane.Core.Abstractions;
using BuildPane.Cli.Composition;
using BuildPane.Core.Models;
using BuildPane.Platform.Metrics;
using Spectre.Console.Cli;

namespace BuildPane.Cli.Commands;

public abstract class BuildPaneCommand<T>(CommandOutput output) : AsyncCommand<T> where T : CommandSettings
{
    protected CommandOutput Output { get; } = output;

    public sealed override async Task<int> ExecuteAsync(CommandContext context, T settings, CancellationToken cancellationToken)
    {
        try { return await RunAsync(settings, cancellationToken); }
        catch (OperationCanceledException error) when (cancellationToken.IsCancellationRequested)
        {
            if (this is WatchCommand or DaemonCommand) return 0;
            if (!string.IsNullOrWhiteSpace(error.Message) && !error.Message.Equals("The operation was canceled.", StringComparison.Ordinal) &&
                !error.Message.Equals("A task was canceled.", StringComparison.Ordinal)) Output.ErrorLine(error.Message);
            return 130;
        }
        catch (BuildPaneException error) { Output.ErrorLine(error.Message); return 1; }
    }

    protected abstract Task<int> RunAsync(T settings, CancellationToken cancellationToken);
}

internal static class CommandHelpers
{
    internal static bool Interactive(CommandOutput output) => output.Console.Profile.Capabilities.Interactive;

    internal static string Required(string? value, string message) =>
        !string.IsNullOrWhiteSpace(value) ? value : throw new BuildPaneException(message);

    internal static T Parse<T>(string? value, T fallback) where T : struct, Enum =>
        value is null ? fallback : Enum.TryParse(value, true, out T result) && Enum.IsDefined(result) ? result
            : throw new BuildPaneException($"Invalid value '{value}'. Expected {string.Join(", ", Enum.GetNames<T>())}.");

    internal static string Duration(TimeSpan duration) => FormattableString.Invariant($"{duration.TotalSeconds:0.#}s");

    internal static string? Clean(string? value) => value is null ? null : Dashboard.Panes.PaneContent.Clean(value);

    internal static string[] DiskPaths(BuildPaneConfig configuration, IAppPaths paths) =>
        configuration.Runners.Count == 0 ? [configuration.Settings.RunnersDirectory ?? paths.RunnersDirectory]
            : configuration.Runners.Select(runner => Path.IsPathRooted(runner.WorkDirectory)
                ? runner.WorkDirectory : Path.Combine(runner.InstallDirectory, runner.WorkDirectory)).ToArray();

    internal static Task<long?> WorkSizeAsync(BuildPaneConfig configuration, CancellationToken cancellationToken) =>
        configuration.Runners.Count == 0 ? Task.FromResult<long?>(0) : WorkFolderScanner.MeasureAsync(configuration.Runners.Select(runner =>
            Path.GetFullPath(Path.Combine(runner.InstallDirectory, runner.WorkDirectory))).ToArray(), cancellationToken);
}
