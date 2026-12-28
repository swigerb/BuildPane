using System.ComponentModel;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using BuildPane.Core.Abstractions;
using BuildPane.Core.Configuration;
using BuildPane.Core.Ipc;
using BuildPane.Core.Models;
using BuildPane.Core.Serialization;
using BuildPane.Platform.Ipc;
using BuildPane.Runner.Processes;
using Microsoft.Extensions.Time.Testing;

namespace BuildPane.Tests.Platform;

public sealed class MachineConnectorTests
{
    private static readonly MachineProfile Ssh = new() { Name = "vm", Ssh = "me@vm" };
    private static readonly MachineProfile Wsl = new() { Name = "linux", Wsl = "Ubuntu" };

    [Fact(Timeout = 60_000)]
    public async Task A_relay_passes_the_daemon_through_and_ends_with_the_connection()
    {
        var paths = new TestPaths();
        using var stop = new CancellationTokenSource();
        var source = new TestSource();
        var bridge = new RunnerBridge(paths, "1.2.3", TimeProvider.System);
        Task server = bridge.ServeAsync(source, stop.Token);
        try
        {
            await ReadyAsync(bridge);
            var processes = new Pipes(async (input, output) =>
            {
                // What a login script may print.
                await output.WriteAsync("Welcome!\r\nNo line break at the end"u8.ToArray(), TestContext.Current.CancellationToken);
                return (await bridge.RelayAsync(input, output, TestContext.Current.CancellationToken) ? 0 : 1, "");
            });
            MachineConnection connection = await Connector(processes).ConnectAsync(Ssh, TestContext.Current.CancellationToken);
            Assert.Equal(MachineStatus.Connected, connection.Status);
            IDashboardSource remote = connection.Source!;
            Assert.Equal(42, remote.Current.ProcessId);
            source.Current = source.Current with { ProcessId = 43, RecentRuns = [new() { Id = Guid.NewGuid(), RunnerId = "r", JobName = new string('é', 300_000), StartedAt = DateTimeOffset.UtcNow }] };
            await UntilAsync(() => remote.Current.ProcessId == 43);
            Assert.True((await remote.SendAsync(new(DashboardCommandKind.RestartRunner, "r"), TestContext.Current.CancellationToken)).Accepted);
            await remote.DisposeAsync();
            Assert.Equal(0, (await processes.Last!.Completion.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken)).ExitCode);

            connection = await Connector(processes).ConnectAsync(Ssh, TestContext.Current.CancellationToken);
            source.Complete("Bye");
            Assert.Equal("Bye", await connection.Source!.Completion.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
            Assert.Equal(0, (await processes.Last!.Completion.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken)).ExitCode);
        }
        finally { await stop.CancelAsync(); await server; paths.Delete(); }
    }

    [Fact(Timeout = 60_000)]
    public async Task Without_a_daemon_the_relay_says_so()
    {
        var paths = new TestPaths();
        var bridge = new RunnerBridge(paths, "1", TimeProvider.System);
        MachineConnection connection = await Connector(new Pipes(async (input, output) => (await bridge.RelayAsync(input, output, TestContext.Current.CancellationToken) ? 0 : 1, ""))).ConnectAsync(Ssh, TestContext.Current.CancellationToken);
        Assert.Equal(MachineStatus.NoDaemon, connection.Status);
        Assert.Contains("'buildpane start' on vm", connection.Message);
    }

    [Theory(Timeout = 60_000)]
    [InlineData(BridgeProtocol.Version + 1, "Update BuildPane on this computer")]
    [InlineData(BridgeProtocol.Version - 1, "Update BuildPane there")]
    public async Task Another_protocol_version_says_which_side_to_update(int version, string expected)
    {
        MachineConnection connection = await Connector(new Pipes(async (input, output) =>
        {
            await GreetAsync(output, "Connected");
            await FrameCodec.ReadAsync(input, BridgeProtocol.MaxClientFrameBytes, TestContext.Current.CancellationToken);
            await FrameCodec.WriteAsync(output, new RejectedMessage(version, "9", "No."), BridgeProtocol.MaxServerFrameBytes, TestContext.Current.CancellationToken);
            return (0, "");
        })).ConnectAsync(Ssh, TestContext.Current.CancellationToken);
        Assert.Equal(MachineStatus.Incompatible, connection.Status);
        Assert.Contains(expected, connection.Message);
    }

    [Theory(Timeout = 60_000)]
    [InlineData("runners", "[null]")]
    [InlineData("alerts", "[null]")]
    [InlineData("runnerSupport", "[null]")]
    [InlineData("recentRuns", "[null]")]
    [InlineData("runners", "null")]
    public async Task A_broken_snapshot_is_refused_first_and_later(string property, string value)
    {
        DashboardSnapshot good = new() { CapturedAt = DateTimeOffset.UtcNow, StartedAt = DateTimeOffset.UtcNow, Version = "1", ProcessId = 7 };
        JsonNode message = JsonSerializer.SerializeToNode<BridgeMessage>(new SnapshotMessage(good), WireJsonContext.Default.BridgeMessage)!;
        message["snapshot"]![property] = JsonNode.Parse(value);
        byte[] json = Encoding.UTF8.GetBytes(message.ToJsonString()), broken = [.. BitConverter.GetBytes(json.Length), .. json];
        async Task<(int, string)> Serve(Stream input, Stream output, bool first)
        {
            await GreetAsync(output, "Connected");
            await FrameCodec.ReadAsync(input, BridgeProtocol.MaxClientFrameBytes, TestContext.Current.CancellationToken);
            await FrameCodec.WriteAsync(output, new WelcomeMessage(BridgeProtocol.Version, "9", BridgeProtocol.Revision), BridgeProtocol.MaxServerFrameBytes, TestContext.Current.CancellationToken);
            if (!first) await FrameCodec.WriteAsync(output, new SnapshotMessage(good), BridgeProtocol.MaxServerFrameBytes, TestContext.Current.CancellationToken);
            await output.WriteAsync(broken, TestContext.Current.CancellationToken);
            await FrameCodec.ReadAsync(input, BridgeProtocol.MaxClientFrameBytes, TestContext.Current.CancellationToken);
            return (0, "");
        }
        Assert.Equal(MachineStatus.Unreachable, (await Connector(new Pipes((input, output) => Serve(input, output, true))).ConnectAsync(Ssh, TestContext.Current.CancellationToken)).Status);
        MachineConnection connection = await Connector(new Pipes((input, output) => Serve(input, output, false))).ConnectAsync(Ssh, TestContext.Current.CancellationToken);
        Assert.Equal(MachineStatus.Connected, connection.Status);
        Assert.Contains("lost", await connection.Source!.Completion.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
        Assert.Equal(7, connection.Source.Current.ProcessId);
    }

    [Theory(Timeout = 60_000)]
    [InlineData("AccessDenied", MachineStatus.Refused, "elevated")]
    [InlineData("Unresponsive", MachineStatus.Refused, "did not accept")]
    [InlineData("NotRunning", MachineStatus.NoDaemon, "buildpane start")]
    public async Task What_the_relay_reports_is_explained(string status, MachineStatus expected, string text)
    {
        MachineConnection connection = await Connector(new Pipes(async (_, output) => { await GreetAsync(output, status); return (1, ""); })).ConnectAsync(Ssh, TestContext.Current.CancellationToken);
        Assert.Equal(expected, connection.Status);
        Assert.Contains(text, connection.Message);
    }

    [Theory(Timeout = 60_000)]
    [InlineData(255, "ssh: connect to host vm port 22: Connection refused\r\n", MachineStatus.Unreachable, "Connection refused")]
    [InlineData(255, "Host key verification failed.\r\n", MachineStatus.Unreachable, "Run 'ssh me@vm' once")]
    [InlineData(255, "@ WARNING: REMOTE HOST IDENTIFICATION HAS CHANGED! @\nHost key verification failed.\n", MachineStatus.Unreachable, "has changed")]
    [InlineData(255, "me@vm: Permission denied (publickey,password).\n", MachineStatus.Unreachable, "without a password")]
    [InlineData(255, "", MachineStatus.Unreachable, "ssh could not connect")]
    [InlineData(127, "sh: 1: exec: buildpane: not found\n", MachineStatus.NotInstalled, "\"command\"")]
    [InlineData(1, "'buildpane' is not recognized as an internal or external command,\r\noperable program or batch file.\r\n", MachineStatus.NotInstalled, "was not found there")]
    [InlineData(1, "Unknown command 'relay'.\n", MachineStatus.Incompatible, "too old")]
    [InlineData(131, "You must install .NET to run this application.\n.NET location: Not found\n", MachineStatus.NotInstalled, "DOTNET_ROOT")]
    [InlineData(3, "", MachineStatus.Unreachable, "exit code 3")]
    public async Task A_command_that_ends_early_is_explained(int exitCode, string error, MachineStatus expected, string text)
    {
        MachineConnection connection = await Connector(new Pipes((_, _) => Task.FromResult((exitCode, error)))).ConnectAsync(Ssh, TestContext.Current.CancellationToken);
        Assert.Equal(expected, connection.Status);
        Assert.Contains(text, connection.Message);
        Assert.Null(connection.Source);
    }

    [Fact(Timeout = 60_000)]
    public async Task Noise_without_end_and_silence_are_given_up_on()
    {
        using var stop = new CancellationTokenSource();
        var noise = new Pipes(async (_, output) =>
        {
            // Writing to a closed pipe in memory does not fail, so this stops when the connector is done with it.
            while (!stop.IsCancellationRequested) await output.WriteAsync(Encoding.ASCII.GetBytes("noise\n"), TestContext.Current.CancellationToken);
            return (0, "");
        });
        try
        {
            Assert.Equal(MachineStatus.Unreachable, (await Connector(noise).ConnectAsync(Ssh, TestContext.Current.CancellationToken)).Status);
            Assert.True(noise.Last!.Disposed);
        }
        finally { await stop.CancelAsync(); }

        var time = new FakeTimeProvider();
        var silence = new Pipes((_, _) => new TaskCompletionSource<(int, string)>().Task);
        Task<MachineConnection> waiting = Connector(silence, time).ConnectAsync(Ssh, TestContext.Current.CancellationToken);
        time.Advance(MachineConnector.Limit);
        MachineConnection connection = await waiting.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Assert.Equal((MachineStatus.Unreachable, "No answer in time."), (connection.Status, connection.Message));
        Assert.True(silence.Last!.Disposed);

        var missing = new Pipes((_, _) => throw new InvalidOperationException()) { Missing = true };
        Assert.Contains("ssh was not found", (await Connector(missing).ConnectAsync(Ssh, TestContext.Current.CancellationToken)).Message);
        using var canceled = new CancellationTokenSource();
        waiting = Connector(silence).ConnectAsync(Ssh, canceled.Token);
        await canceled.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
    }

    [Fact(Timeout = 60_000)]
    public async Task A_wsl_distribution_that_is_not_running_is_not_started()
    {
        // UTF-16 with a byte order mark, as WSL writes it when read as UTF-8.
        string running = "";
        var processes = new Pipes((_, _) => Task.FromResult((127, "sh: not found")))
        {
            Result = spec => new(0, spec.Arguments.Contains("--running") ? running : "\uFEFFU\0b\0u\0n\0t\0u\0\r\0\n\0D\0e\0b\0\r\0\n\0", ""),
        };
        Assert.Equal(MachineStatus.Stopped, (await Connector(processes).ConnectAsync(Wsl, TestContext.Current.CancellationToken)).Status);
        MachineConnection unknown = await Connector(processes).ConnectAsync(Wsl with { Wsl = "Fedora" }, TestContext.Current.CancellationToken);
        Assert.Contains("no distribution named Fedora", unknown.Message);
        Assert.Null(processes.Last);
        running = "Ubuntu\r\n";
        Assert.Equal(MachineStatus.NotInstalled, (await Connector(processes).ConnectAsync(Wsl, TestContext.Current.CancellationToken)).Status);
        Assert.NotNull(processes.Last);
        Assert.Contains("only be shown on Windows", (await new MachineConnector(processes, "1", TimeProvider.System) { IsWindows = false }.ConnectAsync(Wsl, TestContext.Current.CancellationToken)).Message);
    }

    [Fact]
    public void Commands_never_ask_and_keep_the_target_out_of_the_options()
    {
        ProcessSpec ssh = MachineConnector.Command(Ssh with { Command = "~/.dotnet/tools/buildpane" }, "ssh");
        Assert.Equal(["--", "me@vm", "~/.dotnet/tools/buildpane", "relay"], ssh.Arguments.TakeLast(4));
        Assert.Contains("BatchMode=yes", ssh.Arguments);
        Assert.Contains("StrictHostKeyChecking=yes", ssh.Arguments);
        Assert.Equal(["-d", "Ubuntu", "--exec", "sh", "-lc", "exec buildpane relay"], MachineConnector.Command(Wsl, "ssh").Arguments);
    }

    [Theory]
    [InlineData("linux", "Ubuntu-24.04", null, null, true)]
    [InlineData("build-vm", null, "brian@build-vm", "/opt/buildpane/buildpane", true)]
    [InlineData("w", null, "DOMAIN\\me@fe80::1%eth0", "C:\\Tools\\buildpane.exe", true)]
    [InlineData("a/b", null, "vm", null, false)]
    [InlineData("-a", null, "vm", null, false)]
    [InlineData("a", null, null, null, false)]
    [InlineData("a", "Ubuntu", "vm", null, false)]
    [InlineData("a", null, "-oProxyCommand=calc", null, false)]
    [InlineData("a", null, "me@-oProxyCommand=calc", null, false)]
    [InlineData("a", null, "vm; calc", null, false)]
    [InlineData("a", "--exec", null, null, false)]
    [InlineData("a", null, "vm", "buildpane; calc", false)]
    [InlineData("a", null, "vm", "$(calc)", false)]
    [InlineData("a", null, "vm", "-c", false)]
    [InlineData("a", null, "vm\n", null, false)]
    public void Machines_are_validated(string name, string? wsl, string? ssh, string? command, bool valid) =>
        Assert.Equal(valid, ConfigValidator.Validate(new() { Machines = [new() { Name = name, Wsl = wsl, Ssh = ssh, Command = command }] }).Count == 0);

    [Fact]
    public void Machine_names_are_unique() =>
        Assert.Contains(ConfigValidator.Validate(new() { Machines = [Ssh, Ssh with { Name = "VM" }] }), error => error.Contains("Duplicate machine", StringComparison.Ordinal));

    [Fact(Timeout = 60_000)]
    public async Task A_real_child_process_is_ended_with_the_connection()
    {
        if (OperatingSystem.IsWindows()) Assert.Skip("Uses a Unix shell.");
        var pipe = new ProcessRunner().StartPipe(new("sh", ["-c", "echo oops >&2; exec cat"]));
        await pipe.Input.WriteAsync("ping"u8.ToArray(), TestContext.Current.CancellationToken);
        await pipe.Input.FlushAsync(TestContext.Current.CancellationToken);
        byte[] answer = new byte[4];
        await pipe.Output.ReadExactlyAsync(answer, TestContext.Current.CancellationToken);
        Assert.Equal("ping"u8.ToArray(), answer);
        await pipe.DisposeAsync();
        (int exitCode, string error) = await pipe.Completion;
        Assert.NotEqual(0, exitCode);
        Assert.Equal("oops\n", error);
        await pipe.DisposeAsync();

        // A leftover child that holds standard error must not hide why the command ended.
        await using var leftover = new ProcessRunner().StartPipe(new("sh", ["-c", "echo gone >&2; sleep 20 >/dev/null & exit 7"]));
        Assert.Equal((7, "gone\n"), await leftover.Completion.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
    }

    /// <summary>
    /// An administrator's terminal or SSH session is elevated, and the daemon normally is not. GitHub's Windows machines run
    /// tests elevated, and a pipe that belongs to the user and not to the Administrators group is what such a daemon has.
    /// </summary>
    [Fact(Timeout = 60_000)]
    public async Task On_windows_an_elevated_client_reaches_a_daemon_that_is_not_elevated()
    {
        if (!OperatingSystem.IsWindows()) { Assert.Skip("Windows elevation only."); return; }
        using WindowsIdentity identity = WindowsIdentity.GetCurrent();
        if (Environment.GetEnvironmentVariable("CI") == "true") Assert.NotEqual(identity.User, identity.Owner);
        string directory = Path.Combine(Path.GetTempPath(), "buildpane-test-" + Guid.NewGuid().ToString("N")), name = BridgeTransport.PipeName(directory);
        var security = new PipeSecurity();
        security.SetOwner(identity.User!);
        security.AddAccessRule(new PipeAccessRule(identity.User!, PipeAccessRights.FullControl, AccessControlType.Allow));
        await using var server = NamedPipeServerStreamAcl.Create(name, PipeDirection.InOut, 2, PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 0, 0, security);
        Task accepted = server.WaitForConnectionAsync(TestContext.Current.CancellationToken);
        if (identity.User != identity.Owner)
        {
            await using var usual = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => usual.ConnectAsync(5000, TestContext.Current.CancellationToken));
            await accepted;
            server.Disconnect();
            accepted = server.WaitForConnectionAsync(TestContext.Current.CancellationToken);
        }
        await using Stream client = await BridgeTransport.ConnectAsync(directory, directory, TestContext.Current.CancellationToken);
        await accepted;
        // The pipe has no buffer, so a write waits for its reader.
        byte[] received = new byte[2];
        Task reading = server.ReadExactlyAsync(received, TestContext.Current.CancellationToken).AsTask();
        await client.WriteAsync("hi"u8.ToArray(), TestContext.Current.CancellationToken);
        await reading;
        Assert.Equal("hi"u8.ToArray(), received);
    }

    [Fact(Timeout = 60_000)]
    public async Task On_windows_a_pipe_of_another_user_is_refused()
    {
        if (!OperatingSystem.IsWindows()) { Assert.Skip("Windows pipes only."); return; }
        using WindowsIdentity identity = WindowsIdentity.GetCurrent();
        var other = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        string name = "buildpane-test-" + Guid.NewGuid().ToString("N");
        var security = new PipeSecurity();
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.WorldSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
        try { security.SetOwner(other); using var probe = NamedPipeServerStreamAcl.Create(name, PipeDirection.InOut, 2, PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 0, 0, security); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException) { Assert.Skip("This account may not create a pipe for another owner."); }
        await using var server = NamedPipeServerStreamAcl.Create(name, PipeDirection.InOut, 2, PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 0, 0, security);
        Task<Stream> refused = BridgeTransport.ConnectSameUserAsync(name, TestContext.Current.CancellationToken);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => refused);
    }

    private static MachineConnector Connector(Pipes processes, TimeProvider? time = null) => new(processes, "1.0", time ?? TimeProvider.System) { IsWindows = true };

    private static Task GreetAsync(Stream output, string status) =>
        output.WriteAsync(Encoding.UTF8.GetBytes($"\n{RelayGreeting.Prefix}{{\"status\":\"{status}\",\"appVersion\":\"9.9\",\"future\":1}}\n"), TestContext.Current.CancellationToken).AsTask();

    private static async Task ReadyAsync(RunnerBridge bridge)
    {
        for (int i = 0; i < 100; i++)
        {
            BridgeConnection probe = await bridge.ConnectAsync(TimeSpan.FromMilliseconds(500), TestContext.Current.CancellationToken);
            if (probe.Source is { } source) { await source.DisposeAsync(); return; }
            await Task.Delay(20, TestContext.Current.CancellationToken);
        }
        Assert.Fail("The daemon did not start.");
    }

    private static async Task UntilAsync(Func<bool> condition)
    {
        for (int i = 0; i < 500 && !condition(); i++) await Task.Delay(20, TestContext.Current.CancellationToken);
        Assert.True(condition());
    }

    /// <summary>Children that run in this process, connected through memory.</summary>
    private sealed class Pipes(Func<Stream, Stream, Task<(int ExitCode, string Error)>> run) : IProcessRunner
    {
        internal bool Missing { get; init; }
        internal Func<ProcessSpec, ProcessResult> Result { get; init; } = _ => throw new NotSupportedException();
        internal MemoryPipe? Last { get; private set; }

        public IProcessPipe StartPipe(ProcessSpec spec)
        {
            if (Missing) throw new Win32Exception(2);
            return Last = new MemoryPipe(run);
        }

        public Task<ProcessResult> RunAsync(ProcessSpec spec, TimeSpan timeout, CancellationToken cancellationToken = default) => Task.FromResult(Result(spec));
        public IManagedProcess Start(ProcessSpec spec) => throw new NotSupportedException();
        public int StartDetached(ProcessSpec spec) => throw new NotSupportedException();
    }

    private sealed class MemoryPipe : IProcessPipe
    {
        private readonly System.IO.Pipelines.Pipe toChild = new(), fromChild = new();

        internal MemoryPipe(Func<Stream, Stream, Task<(int, string)>> run)
        {
            Input = toChild.Writer.AsStream();
            Output = fromChild.Reader.AsStream();
            Completion = Task.Run(async () =>
            {
                try { return await run(toChild.Reader.AsStream(), fromChild.Writer.AsStream()); }
                catch (Exception error) when (error is IOException or InvalidOperationException) { return (1, ""); }
                finally { await fromChild.Writer.CompleteAsync(); }
            });
        }

        internal bool Disposed { get; private set; }
        public Stream Input { get; }
        public Stream Output { get; }
        public Task<(int ExitCode, string Error)> Completion { get; }

        public async ValueTask DisposeAsync()
        {
            Disposed = true;
            await toChild.Writer.CompleteAsync();
            await fromChild.Reader.CompleteAsync();
        }
    }
}
