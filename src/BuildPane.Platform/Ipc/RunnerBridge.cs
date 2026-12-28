using System.Net.Sockets;
using BuildPane.Core.Abstractions;
using BuildPane.Core.Ipc;
using BuildPane.Core.Models;
using BuildPane.Core.Serialization;

namespace BuildPane.Platform.Ipc;

public sealed class RunnerBridge(IAppPaths paths, string appVersion, TimeProvider time) : IRunnerBridge
{
    public static string? SocketPathProblem(string runtimeDirectory) =>
        OperatingSystem.IsMacOS() ? BridgeTransport.SocketPathProblem(runtimeDirectory, true) :
        OperatingSystem.IsLinux() ? BridgeTransport.SocketPathProblem(runtimeDirectory, false) : null;

    public async Task ServeAsync(IDashboardSource source, CancellationToken cancellationToken = default)
    {
        if (SocketPathProblem(paths.RuntimeDirectory) is { } problem) throw new BuildPaneException(problem);
        paths.EnsureCreated();
        if (!OperatingSystem.IsWindows())
        {
            if (File.Exists(BridgeTransport.SocketPath(paths.RuntimeDirectory)))
            {
                try
                {
                    using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
                    await using var stream = await BridgeTransport.ConnectAsync(paths.DataDirectory, paths.RuntimeDirectory, timeout.Token);
                    throw new IOException("A bridge is already listening.");
                }
                catch (SocketException) { BridgeTransport.RemoveStaleSocket(paths.RuntimeDirectory); }
                catch (OperationCanceledException) { BridgeTransport.RemoveStaleSocket(paths.RuntimeDirectory); }
            }
        }
        using var server = new BridgeServer(source, appVersion, time);
        await server.RunAsync(paths, cancellationToken);
    }

    public async Task<BridgeConnection> ConnectAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        if (SocketPathProblem(paths.RuntimeDirectory) is not null)
            return new BridgeConnection(BridgeConnectStatus.NotRunning, Message: "No daemon is running.");
        (BridgeConnection connection, _) = await OpenAsync(paths.RuntimeDirectory, timeout, false,
            (stream, token) => BridgeClientSource.ConnectAsync(stream, appVersion, time, token), cancellationToken);
        return connection;
    }

    public async Task<bool> RelayAsync(Stream input, Stream output, CancellationToken cancellationToken = default)
    {
        BridgeConnection connection = new(BridgeConnectStatus.NotRunning, Message: "No daemon is running.");
        Stream? daemon = null;
        foreach (string directory in RelayDirectories())
        {
            if (SocketPathProblem(directory) is not null) continue;
            (connection, daemon) = await OpenAsync(directory, TimeSpan.FromSeconds(5), true, (_, _) => Task.FromResult(new BridgeConnection(BridgeConnectStatus.Connected)), cancellationToken);
            if (connection.Status != BridgeConnectStatus.NotRunning) break;
        }
        string greeting = System.Text.Json.JsonSerializer.Serialize(new RelayGreeting(connection.Status, appVersion, connection.Message), WireJsonContext.Default.RelayGreeting);
        // The first line break ends whatever a login script has printed.
        await output.WriteAsync(System.Text.Encoding.UTF8.GetBytes("\n" + RelayGreeting.Prefix + greeting + "\n"), cancellationToken);
        await output.FlushAsync(cancellationToken);
        if (daemon is null) return false;
        await using (daemon)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            Task[] copies = [CopyAsync(input, daemon, linked.Token), CopyAsync(daemon, output, linked.Token)];
            // Either side closing ends the relay. A read from standard input cannot be canceled, so it is not waited for.
            await Task.WhenAny(copies);
            await linked.CancelAsync();
        }
        cancellationToken.ThrowIfCancellationRequested();
        return true;
    }

    private static async Task CopyAsync(Stream from, Stream to, CancellationToken cancellationToken)
    {
        byte[] buffer = new byte[64 * 1024];
        try
        {
            while (await from.ReadAsync(buffer, cancellationToken) is > 0 and var count)
            {
                await to.WriteAsync(buffer.AsMemory(0, count), cancellationToken);
                await to.FlushAsync(cancellationToken);
            }
        }
        catch (Exception e) when (e is IOException or SocketException or ObjectDisposedException or OperationCanceledException) { }
    }

    /// <summary>
    /// A session that SSH or WSL opens can lack the <c>XDG_RUNTIME_DIR</c> that the daemon had, or have one that it lacked.
    /// </summary>
    private IEnumerable<string> RelayDirectories()
    {
        List<string> directories = [paths.RuntimeDirectory];
        if (OperatingSystem.IsLinux() && string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("BUILDPANE_HOME")))
            directories.AddRange(Path.Combine(paths.DataDirectory, "run"), $"/run/user/{BridgeTransport.GetEuid()}/buildpane");
        return directories.Distinct();
    }

    /// <summary>Connects and maps every way in which that can fail to a status.</summary>
    private async Task<(BridgeConnection Connection, Stream? Stream)> OpenAsync(string runtimeDirectory, TimeSpan timeout, bool anyElevation,
        Func<Stream, CancellationToken, Task<BridgeConnection>> greet, CancellationToken cancellationToken)
    {
        using var timer = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timer.CancelAfter(timeout);
        try
        {
            if (OperatingSystem.IsWindows())
            {
                if (!BridgeTransport.PipeExists(paths.DataDirectory) &&
                    !await WaitForPipeAsync(() => BridgeTransport.PipeExists(paths.DataDirectory), time, cancellationToken, timer.Token))
                    return (new(BridgeConnectStatus.NotRunning, Message: "No daemon is running."), null);
            }
            Stream stream = await BridgeTransport.ConnectAsync(paths.DataDirectory, runtimeDirectory, timer.Token, anyElevation);
            return (await greet(stream, timer.Token), stream);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return (new(BridgeConnectStatus.Unresponsive, Message: "The daemon did not answer in time."), null);
        }
        catch (Exception e) when (e is IOException or SocketException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or
                                  System.Text.Json.JsonException or InvalidDataException or NotSupportedException or FormatException)
        {
            if (e is UnauthorizedAccessException) return (new(BridgeConnectStatus.AccessDenied, Message: e.Message), null);
            if ((e is FileNotFoundException or DirectoryNotFoundException) && !OperatingSystem.IsWindows() ||
                e is SocketException { SocketErrorCode: SocketError.ConnectionRefused or SocketError.AddressNotAvailable } ||
                e is TimeoutException && !OperatingSystem.IsWindows() ||
                e is System.ComponentModel.Win32Exception { NativeErrorCode: 2 } && !OperatingSystem.IsWindows() ||
                e is IOException && !OperatingSystem.IsWindows() && !File.Exists(BridgeTransport.SocketPath(runtimeDirectory)))
                return (new(BridgeConnectStatus.NotRunning, Message: "No daemon is running."), null);
            return (new(BridgeConnectStatus.Unresponsive, Message: e.Message), null);
        }
    }

    internal static async Task<bool> WaitForPipeAsync(Func<bool> exists, TimeProvider time, CancellationToken cancellationToken, CancellationToken deadline)
    {
        using var probe = new CancellationTokenSource(TimeSpan.FromMilliseconds(200), time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline, probe.Token);
        try
        {
            while (true)
            {
                if (exists()) return true;
                await Task.Delay(TimeSpan.FromMilliseconds(25), time, linked.Token);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && linked.IsCancellationRequested) { return false; }
    }
}
