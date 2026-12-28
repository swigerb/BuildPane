using System.ComponentModel;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using BuildPane.Core.Abstractions;
using BuildPane.Core.Ipc;
using BuildPane.Core.Models;
using BuildPane.Core.Serialization;

namespace BuildPane.Platform.Ipc;

/// <summary>Starts <c>buildpane relay</c> on another machine through <c>ssh</c> or <c>wsl.exe</c> and speaks the daemon protocol with it.</summary>
public sealed class MachineConnector(IProcessRunner processes, string appVersion, TimeProvider time) : IMachineConnector
{
    internal static readonly TimeSpan Limit = TimeSpan.FromSeconds(25);
    private const int MaxNoise = 64 * 1024;

    internal bool IsWindows { get; init; } = OperatingSystem.IsWindows();

    public async Task<MachineConnection> ConnectAsync(MachineProfile machine, CancellationToken cancellationToken = default)
    {
        using var limit = new CancellationTokenSource(Limit, time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, limit.Token);
        IProcessPipe? pipe = null;
        bool connected = false;
        try
        {
            if (machine.Wsl is not null && await WslProblemAsync(machine.Wsl, linked.Token) is { } stopped) return stopped;
            pipe = processes.StartPipe(Command(machine, SshProgram()));
            RelayGreeting? greeting = await ReadGreetingAsync(pipe.Output, linked.Token);
            if (greeting is null) return Explain(machine, await pipe.Completion.WaitAsync(linked.Token));
            if (greeting.Status != BridgeConnectStatus.Connected) return Refusal(machine, greeting);
            BridgeConnection bridge = await BridgeClientSource.ConnectAsync(new PipeStream(pipe), appVersion, time, linked.Token);
            connected = bridge.Status == BridgeConnectStatus.Connected;
            return bridge.Status switch
            {
                BridgeConnectStatus.Connected => new(MachineStatus.Connected, bridge.Source),
                BridgeConnectStatus.IncompatibleVersion => new(MachineStatus.Incompatible, Message: bridge.PeerProtocol > BridgeProtocol.Version
                    ? $"{machine.Name} has a newer BuildPane ({greeting.AppVersion}). Update BuildPane on this computer."
                    : $"{machine.Name} has an older daemon ({greeting.AppVersion}). Update BuildPane there and restart its daemon."),
                _ => new(MachineStatus.Refused, Message: bridge.Message),
            };
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new(MachineStatus.Unreachable, Message: "No answer in time.");
        }
        catch (Win32Exception)
        {
            return new(MachineStatus.Unreachable, Message: machine.Ssh is null ? "WSL is not installed on this computer." : "ssh was not found on this computer.");
        }
        catch (Exception e) when (e is IOException or JsonException or InvalidDataException or FormatException or TimeoutException or SocketException or NotSupportedException or ObjectDisposedException)
        {
            return new(MachineStatus.Unreachable, Message: "The connection was lost while it was being set up.");
        }
        finally { if (!connected && pipe is not null) await pipe.DisposeAsync(); }
    }

    /// <summary>Validated by <c>ConfigValidator</c>: no value can be read as an option, and none has spaces or quotes.</summary>
    internal static ProcessSpec Command(MachineProfile machine, string ssh)
    {
        string command = machine.Command ?? "buildpane";
        if (machine.Wsl is { } distribution)
            // A login shell, because WSL otherwise leaves out what the profile adds to the PATH.
            return new(WslProgram(), ["-d", distribution, "--exec", "sh", "-lc", $"exec {command} relay"]) { Environment = new Dictionary<string, string?> { ["WSL_UTF8"] = "1" } };
        return new(ssh, ["-T", "-a", "-x",
            // Never ask for a password or whether to trust a host, and use none of the forwardings in the user's configuration.
            "-o", "BatchMode=yes", "-o", "StrictHostKeyChecking=yes", "-o", "ClearAllForwardings=yes", "-o", "PermitLocalCommand=no",
            // Sessions in other terminals must not depend on this one, and a configured command must not replace the relay.
            "-o", "ControlMaster=no", "-o", "RemoteCommand=none",
            "-o", "ConnectTimeout=10", "-o", "ServerAliveInterval=15", "-o", "ServerAliveCountMax=3",
            "--", machine.Ssh!, command, "relay"]);
    }

    private static string WslProgram() => OperatingSystem.IsWindows() ? Path.Combine(Environment.SystemDirectory, "wsl.exe") : "wsl.exe";

    /// <summary>The one that comes with Windows, so that nothing in the current folder is started instead.</summary>
    private static string SshProgram()
    {
        string system = Path.Combine(Environment.SystemDirectory, "OpenSSH", "ssh.exe");
        return OperatingSystem.IsWindows() && File.Exists(system) ? system : "ssh";
    }

    private async Task<MachineConnection?> WslProblemAsync(string distribution, CancellationToken cancellationToken)
    {
        if (!IsWindows) return new(MachineStatus.Unreachable, Message: "WSL machines can only be shown on Windows.");
        if (await ListedAsync("--running")) return null;
        return await ListedAsync(null) ? new(MachineStatus.Stopped, Message: "WSL is not running this distribution. BuildPane does not start it.")
            : new(MachineStatus.Unreachable, Message: $"WSL has no distribution named {distribution}. 'wsl --list' shows the names.");

        async Task<bool> ListedAsync(string? filter)
        {
            string[] arguments = filter is null ? ["--list", "--quiet"] : ["--list", filter, "--quiet"];
            ProcessResult result = await processes.RunAsync(new(WslProgram(), arguments) { Environment = new Dictionary<string, string?> { ["WSL_UTF8"] = "1" } }, TimeSpan.FromSeconds(10), cancellationToken);
            // Older versions of WSL ignore WSL_UTF8 and write UTF-16. The names are ASCII, so only zero bytes are in the way.
            return result.StandardOutput.Replace("\0", "", StringComparison.Ordinal).Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Any(line => line.TrimStart('\uFEFF').Equals(distribution, StringComparison.OrdinalIgnoreCase));
        }
    }

    /// <returns>Null when the other side closed without a greeting.</returns>
    internal static async Task<RelayGreeting?> ReadGreetingAsync(Stream stream, CancellationToken cancellationToken)
    {
        // Byte by byte, because what follows the line belongs to the daemon.
        byte[] one = new byte[1];
        var line = new List<byte>();
        for (int read = 0; read < MaxNoise; read++)
        {
            if (await stream.ReadAsync(one, cancellationToken) == 0) return null;
            if (one[0] != '\n') { line.Add(one[0]); continue; }
            string text = Encoding.UTF8.GetString([.. line]).TrimEnd('\r');
            line.Clear();
            if (text.StartsWith(RelayGreeting.Prefix, StringComparison.Ordinal))
                return JsonSerializer.Deserialize(text[RelayGreeting.Prefix.Length..], WireJsonContext.Default.RelayGreeting) ?? throw new InvalidDataException("The relay sent an empty greeting.");
        }
        throw new InvalidDataException("The relay did not introduce itself.");
    }

    private static MachineConnection Refusal(MachineProfile machine, RelayGreeting greeting) => greeting.Status switch
    {
        BridgeConnectStatus.NotRunning => new(MachineStatus.NoDaemon, Message: $"No daemon is running there. Run 'buildpane start' on {machine.Name}."),
        BridgeConnectStatus.AccessDenied => new(MachineStatus.Refused, Message: "The daemon there runs elevated or as another user. Start it as the user that signs in."),
        _ => new(MachineStatus.Refused, Message: greeting.Message ?? "The daemon there did not accept the connection."),
    };

    /// <summary>Works out why there was no relay from what <c>ssh</c>, <c>wsl.exe</c> or the shell on the other side left behind.</summary>
    internal static MachineConnection Explain(MachineProfile machine, (int ExitCode, string Error) result)
    {
        string error = result.Error.Replace("\0", "", StringComparison.Ordinal);
        string command = machine.Command ?? "buildpane";
        bool Has(string text) => error.Contains(text, StringComparison.OrdinalIgnoreCase);
        if (Has("Unknown command 'relay'"))
            return new(MachineStatus.Incompatible, Message: $"BuildPane on {machine.Name} is too old. Update it there and restart its daemon.");
        // 255 is ssh's own exit code, for example when it could not connect.
        if (machine.Ssh is { } host && result.ExitCode == 255)
        {
            if (Has("REMOTE HOST IDENTIFICATION HAS CHANGED"))
                return new(MachineStatus.Unreachable, Message: $"The host key has changed, which can mean that this is another machine. Check it with 'ssh {host}'.");
            if (Has("Host key verification failed"))
                return new(MachineStatus.Unreachable, Message: $"The host key is not known yet. Run 'ssh {host}' once and accept it.");
            if (Has("Permission denied"))
                return new(MachineStatus.Unreachable, Message: $"The sign-in was refused. 'ssh {host}' has to work without a password.");
            return new(MachineStatus.Unreachable, Message: LastLine(error) ?? "ssh could not connect.");
        }
        // The .NET host's exit code for a missing runtime. Its text also says "not found".
        if (result.ExitCode == 131 || Has("You must install .NET") || Has("install or update .NET"))
            return new(MachineStatus.NotInstalled, Message: "BuildPane is there, but it found no .NET in that session. Install .NET for all users there, or set DOTNET_ROOT for such sessions.");
        // 127 comes from Unix shells, 9009 and the texts from cmd and PowerShell.
        if (result.ExitCode is 126 or 127 or 9009 || Has("is not recognized") || Has("not found") || Has("No such file"))
            return new(MachineStatus.NotInstalled, Message: $"'{command}' was not found there. Install BuildPane, or set \"command\" to its full path.");
        return new(MachineStatus.Unreachable, Message: LastLine(error) ?? $"The connection ended with exit code {result.ExitCode}.");
    }

    private static string? LastLine(string text) =>
        text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault();

    /// <summary>The child's output to read and its input to write. Disposing ends the child.</summary>
    private sealed class PipeStream(IProcessPipe pipe) : Stream
    {
        private int disposed;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => pipe.Input.Flush();
        public override Task FlushAsync(CancellationToken cancellationToken) => pipe.Input.FlushAsync(cancellationToken);
        public override int Read(byte[] buffer, int offset, int count) => pipe.Output.Read(buffer, offset, count);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => pipe.Output.ReadAsync(buffer, cancellationToken);
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => pipe.Output.ReadAsync(buffer, offset, count, cancellationToken);
        public override void Write(byte[] buffer, int offset, int count) => pipe.Input.Write(buffer, offset, count);
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) => pipe.Input.WriteAsync(buffer, cancellationToken);
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => pipe.Input.WriteAsync(buffer, offset, count, cancellationToken);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        protected override void Dispose(bool disposing)
        {
            if (disposing && Interlocked.Exchange(ref disposed, 1) == 0) _ = pipe.DisposeAsync().AsTask();
            base.Dispose(disposing);
        }

        public override async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref disposed, 1) == 0) await pipe.DisposeAsync();
            await base.DisposeAsync();
        }
    }
}
