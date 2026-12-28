using BuildPane.Core.Abstractions;
using BuildPane.Cli.Composition;
using BuildPane.Core.Models;
using BuildPane.Platform.Metrics;
using Spectre.Console.Cli;

namespace BuildPane.Cli.Commands;

public abstract class BuildPaneCommand<T>(CommandOutput output) : AsyncCommand<T> where T : GlobalSettings
{
    protected CommandOutput Output { get; } = output;

    public sealed override async Task<int> ExecuteAsync(CommandContext context, T settings, CancellationToken cancellationToken)
    {
        Output.NoInput = settings.NoInput;
        Output.JsonMode = settings is IJsonSettings { Json: true };
        try { return await RunAsync(settings, cancellationToken); }
        catch (OperationCanceledException error) when (cancellationToken.IsCancellationRequested)
        {
            if (this is WatchCommand or DaemonCommand) return 0;
            if (Output.JsonMode) Output.Failure(ErrorCodes.Canceled, error.Message);
            else if (!string.IsNullOrWhiteSpace(error.Message) && !error.Message.Equals("The operation was canceled.", StringComparison.Ordinal) &&
                !error.Message.Equals("A task was canceled.", StringComparison.Ordinal)) Output.ErrorLine(error.Message);
            return 130;
        }
        catch (BuildPaneException error) { Output.Failure(error.Code, error.Message); return 1; }
    }

    protected abstract Task<int> RunAsync(T settings, CancellationToken cancellationToken);
}

internal static class CommandHelpers
{
    internal sealed record WorkSizeResult(long? Bytes, bool TimedOut = false);

    internal static bool Interactive(CommandOutput output) => !output.NoInput && !output.JsonMode && output.Console.Profile.Capabilities.Interactive;

    internal static string Required(string? value, string message) =>
        !string.IsNullOrWhiteSpace(value) ? value : throw new BuildPaneException(message) { Code = ErrorCodes.InputRequired };

    internal static T Parse<T>(string? value, T fallback) where T : struct, Enum =>
        value is null ? fallback : Enum.TryParse(value, true, out T result) && Enum.IsDefined(result) ? result
            : throw new BuildPaneException($"Invalid value '{value}'. Expected {string.Join(", ", Enum.GetNames<T>())}.") { Code = ErrorCodes.InvalidArgument };

    internal static long RunId(string text) =>
        long.TryParse(text, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out long id) && id > 0 ? id
            : throw new BuildPaneException("Run ID must be a positive GitHub workflow run ID.") { Code = ErrorCodes.InvalidArgument };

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

    internal static async Task<long?> WorkSizeAsync(BuildPaneConfig configuration, CancellationToken cancellationToken, TimeSpan? timeout = null,
        TimeProvider? time = null, Func<IReadOnlyList<string>, CancellationToken, Task<long?>>? measure = null) =>
        (await WorkSizeResultAsync(configuration, cancellationToken, timeout, time, measure)).Bytes;

    internal static async Task<WorkSizeResult> WorkSizeResultAsync(BuildPaneConfig configuration, CancellationToken cancellationToken, TimeSpan? timeout = null,
        TimeProvider? time = null, Func<IReadOnlyList<string>, CancellationToken, Task<long?>>? measure = null)
    {
        if (configuration.Runners.Count == 0) return new(0);
        cancellationToken.ThrowIfCancellationRequested();
        TimeSpan window = timeout ?? TimeSpan.FromMilliseconds(250);
        if (window <= TimeSpan.Zero) return new(null, true);
        using var limit = new CancellationTokenSource(window, time ?? TimeProvider.System);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, limit.Token);
        try
        {
            long? bytes = await (measure ?? WorkFolderScanner.MeasureAsync)(configuration.Runners.Select(runner =>
                Path.GetFullPath(Path.Combine(runner.InstallDirectory, runner.WorkDirectory))).ToArray(), linked.Token);
            return new(bytes);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && limit.IsCancellationRequested) { return new(null, true); }
    }
}
