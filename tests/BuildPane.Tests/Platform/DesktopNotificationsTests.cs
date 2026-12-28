using System.ComponentModel;
using System.Text;
using BuildPane.Core.Abstractions;
using BuildPane.Platform.Notifications;
using BuildPane.Runner.Processes;
using static BuildPane.Platform.Notifications.DesktopNotifications;

namespace BuildPane.Tests.Platform;

public sealed class DesktopNotificationsTests
{
    private const string Hostile = "-x '; exit 7 #\" $(id) <b>&\"";
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(true, "unix:path=/bus", null, false, null)]
    [InlineData(true, null, "/run/user/1000", true, null)]
    [InlineData(true, null, "/run/user/1000", false, "desktop session")]
    [InlineData(true, null, null, false, "desktop session")]
    [InlineData(false, "unix:path=/bus", null, false, "notify-send was not found")]
    public async Task Linux_needs_notify_send_and_a_session_bus(bool installed, string? bus, string? runtime, bool socket, string? problem)
    {
        var files = new List<string>();
        if (installed) files.Add("/usr/bin/notify-send");
        if (socket) files.Add("/run/user/1000/bus");
        var desktop = Create(OSPlatformKind.Linux, new(), files, new() { ["PATH"] = "/bin:/usr/bin", ["DBUS_SESSION_BUS_ADDRESS"] = bus, ["XDG_RUNTIME_DIR"] = runtime });
        AssertProblem(problem, await desktop.CheckAsync(Token));
    }

    [Theory]
    [InlineData("Aqua\n", null)]
    [InlineData("Background\n", "desktop session")]
    public async Task Mac_needs_a_graphical_session(string manager, string? problem)
    {
        var processes = new FakeProcesses { Result = _ => new(0, manager, "") };
        AssertProblem(problem, await Create(OSPlatformKind.MacOS, processes).CheckAsync(Token));
    }

    [Theory]
    [InlineData(1, false, null)]
    [InlineData(0, false, "desktop session")]
    [InlineData(1, true, "turned off")]
    public async Task Windows_needs_a_session_with_a_desktop_and_notifications(int session, bool turnedOff, string? problem)
    {
        const string shell = @"C:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe";
        AssertProblem(problem, await Create(OSPlatformKind.Windows, new(), [shell], session: session, turnedOff: turnedOff).CheckAsync(Token));
    }

    [Fact]
    public async Task Untrusted_text_stays_data()
    {
        var processes = new FakeProcesses();
        foreach (OSPlatformKind platform in Enum.GetValues<OSPlatformKind>()) Assert.Null(await Create(platform, processes).SendAsync(Hostile, Hostile, Token));

        ProcessSpec windows = processes.Calls[0], mac = processes.Calls[1], linux = processes.Calls[2];
        Assert.DoesNotContain("exit 7", Encoding.Unicode.GetString(Convert.FromBase64String(windows.Arguments[^1])));
        Assert.Equal([Hostile, Hostile, null], windows.Environment.Values);
        Assert.Null(windows.Environment["PSModulePath"]);
        Assert.Equal(["--", Hostile, Hostile], mac.Arguments.TakeLast(3));
        Assert.Equal(["--", Hostile, "-x '; exit 7 #\" $(id) &lt;b&gt;&amp;\""], linux.Arguments.TakeLast(3));
    }

    [Theory]
    [InlineData("No notification service\nmore", "No notification service")]
    [InlineData("", "notify-send exited with code 1.")]
    [InlineData("#< CLIXML <Objs>", "notify-send exited with code 1.")]
    [InlineData("#< CLIXML\r\nTurned off.\r\n<Objs Version=\"1.1.0.1\"></Objs>", "Turned off.")]
    public async Task A_failed_command_gives_one_line(string error, string expected)
    {
        var processes = new FakeProcesses { Result = _ => new(1, "", error) };
        Assert.Equal(expected, await Create(OSPlatformKind.Linux, processes).SendAsync("a", "b", Token));
    }

    [Fact]
    public async Task A_command_that_hangs_or_is_missing_is_a_problem_not_an_exception()
    {
        var processes = new FakeProcesses { Result = _ => throw new TimeoutException() };
        Assert.Equal("notify-send did not answer in time.", await Create(OSPlatformKind.Linux, processes).SendAsync("a", "b", Token));
        processes.Result = _ => throw new Win32Exception(2);
        Assert.StartsWith("notify-send could not be started", await Create(OSPlatformKind.Linux, processes).SendAsync("a", "b", Token));
    }

    [Fact]
    public async Task The_real_desktop_accepts_a_notification()
    {
        // Only there, so that running the tests doesn't show notifications to a developer.
        Assert.SkipUnless(Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true", "Shows a real notification; runs in CI only.");
        var desktop = new DesktopNotifications(new ProcessRunner());
        if (await desktop.CheckAsync(Token) is { } problem) Assert.Skip(problem);
        Assert.Null(await desktop.SendAsync("BuildPane test", Hostile, Token));
    }

    private static DesktopNotifications Create(OSPlatformKind platform, FakeProcesses processes, List<string>? files = null, Dictionary<string, string?>? environment = null, int session = 1, bool turnedOff = false) =>
        new(processes, platform, name => environment?.GetValueOrDefault(name), path => files?.Contains(path) == true, () => session, () => turnedOff);

    private static void AssertProblem(string? expected, string? actual)
    {
        if (expected is null) Assert.Null(actual);
        else Assert.Contains(expected, actual);
    }
}
