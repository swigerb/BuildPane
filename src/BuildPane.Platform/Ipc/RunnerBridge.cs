using System.Net.Sockets;
using BuildPane.Core.Abstractions;
using BuildPane.Core.Models;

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
        using var timer = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timer.CancelAfter(timeout);
        try
        {
            if (OperatingSystem.IsWindows())
            {
                if (!BridgeTransport.PipeExists(paths.DataDirectory) &&
                    !await WaitForPipeAsync(() => BridgeTransport.PipeExists(paths.DataDirectory), time, cancellationToken, timer.Token))
                    return new BridgeConnection(BridgeConnectStatus.NotRunning, Message: "No daemon is running.");
            }
            Stream stream = await BridgeTransport.ConnectAsync(paths.DataDirectory, paths.RuntimeDirectory, timer.Token);
            return await BridgeClientSource.ConnectAsync(stream, appVersion, time, timer.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new BridgeConnection(BridgeConnectStatus.Unresponsive, Message: "The daemon did not answer in time.");
        }
        catch (Exception e) when (e is IOException or SocketException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or
                                  System.Text.Json.JsonException or InvalidDataException or NotSupportedException or FormatException)
        {
            if (e is UnauthorizedAccessException) return new BridgeConnection(BridgeConnectStatus.AccessDenied, Message: e.Message);
            if ((e is FileNotFoundException or DirectoryNotFoundException) && !OperatingSystem.IsWindows() ||
                e is SocketException { SocketErrorCode: SocketError.ConnectionRefused or SocketError.AddressNotAvailable } ||
                e is TimeoutException && !OperatingSystem.IsWindows() ||
                e is System.ComponentModel.Win32Exception { NativeErrorCode: 2 } && !OperatingSystem.IsWindows() ||
                e is IOException && !OperatingSystem.IsWindows() && !File.Exists(BridgeTransport.SocketPath(paths.RuntimeDirectory)))
                return new BridgeConnection(BridgeConnectStatus.NotRunning, Message: "No daemon is running.");
            return new BridgeConnection(BridgeConnectStatus.Unresponsive, Message: e.Message);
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
