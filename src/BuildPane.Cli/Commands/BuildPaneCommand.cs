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

    internal static long? MeasuredWorkSize(BuildPaneConfig configuration, DashboardSnapshot? snapshot)
    {
        if (configuration.Runners.Count == 0) return 0;
        if (snapshot?.Host is not { } host) return null;
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        string[] names = configuration.Runners.Select(runner => Path.GetFullPath(Path.Combine(runner.InstallDirectory, runner.WorkDirectory)))
            .Distinct(comparer).ToArray();
        long total = 0;
        foreach (string name in names)
        {
            if (names.Any(other => !comparer.Equals(name, other) && name.StartsWith(Path.EndsInDirectorySeparator(other) ? other : other + Path.DirectorySeparatorChar,
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))) continue;
            DiskMetrics? disk = host.Disks.FirstOrDefault(disk => comparer.Equals(Path.GetFullPath(disk.Path), name));
            if (disk?.WorkBytes is not { } bytes) return null;
            total += bytes;
        }
        return total;
    }

    internal static async Task<long?> WorkSizeAsync(BuildPaneConfig configuration, CancellationToken cancellationToken, TimeSpan? timeout = null)
    {
        if (configuration.Runners.Count == 0) return 0;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        TimeSpan window = timeout ?? TimeSpan.FromMilliseconds(250);
        if (window <= TimeSpan.Zero) { cancellationToken.ThrowIfCancellationRequested(); return null; }
        limit.CancelAfter(window);
        try
        {
            return await WorkFolderScanner.MeasureAsync(configuration.Runners.Select(runner =>
                Path.GetFullPath(Path.Combine(runner.InstallDirectory, runner.WorkDirectory))).ToArray(), limit.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && limit.IsCancellationRequested) { return null; }
    }
}
