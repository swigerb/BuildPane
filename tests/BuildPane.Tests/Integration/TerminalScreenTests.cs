namespace BuildPane.Tests.Integration;

public sealed class TerminalScreenTests
{
    [Theory]
    [InlineData("\a", false)]
    [InlineData("\a", true)]
    [InlineData("\u001b\\", false)]
    [InlineData("\u001b\\", true)]
    public void Osc_windows_title_ends_only_at_its_complete_terminator(string terminator, bool split)
    {
        var screen = new TerminalScreen(120, 3);
        string title = "\u001b]0;D:\\a\\BuildPane\\BuildPane\\tests\\BuildPane.FakeListener.exe";
        void Write(string text)
        {
            if (split) foreach (char c in text) screen.Write(c.ToString());
            else screen.Write(text);
        }
        Write("READY" + title);
        Assert.StartsWith("READY", screen.Text);
        Assert.DoesNotContain("BuildPane", screen.Text);
        Write(terminator + "KEY");
        Assert.StartsWith("READYKEY", screen.Text);
        Assert.DoesNotContain("BuildPane", screen.Text);
    }

    [Fact]
    public void Cursor_erases_styles_and_wrapping_change_the_visible_screen()
    {
        var screen = new TerminalScreen(8, 3);
        screen.Write("12345678");
        screen.Write("\u001b[2;1Hold\u001b[2K\u001b[2;1Hnew\u001b[1;1H\u001b[31mX\u001b[0m");
        Assert.Equal("X2345678\nnew     \n        ", screen.Text);
        screen.Write("\u001b[3;1H123456789");
        Assert.Equal("new     \n12345678\n9       ", screen.Text);
        screen.Write("\u001b[1;2H\u001b[2X");
        Assert.Equal("n       \n12345678\n9       ", screen.Text);
    }

    [Fact]
    public async Task Pseudo_terminal_runs_a_process_and_replays_keys_and_resizes()
    {
        string file = OperatingSystem.IsWindows() ? "buildpane.exe" : "buildpane";
        await using var terminal = PseudoTerminal.Start(Path.Combine(AppContext.BaseDirectory, file), ["--help"], new Dictionary<string, string?>(), 100, 60);
        await terminal.WaitAsync(text => text.Contains("USAGE", StringComparison.OrdinalIgnoreCase), "CLI help", TestContext.Current.CancellationToken);
        int exit = await terminal.WaitForExitAsync(TestContext.Current.CancellationToken);
        Assert.True(exit == 0, $"CLI help exited {exit}.\n{terminal.Diagnostic()}");
    }

    [Fact]
    public async Task Pseudo_terminal_replays_keys_and_resizes_after_the_child_is_ready()
    {
        string file = OperatingSystem.IsWindows() ? "BuildPane.FakeListener.exe" : "BuildPane.FakeListener";
        await using var terminal = PseudoTerminal.Start(Path.Combine(AppContext.BaseDirectory, file), ["--terminal"], new Dictionary<string, string?>(), 100, 25);
        await terminal.WaitAsync(text => text.Contains("TERMINAL READY", StringComparison.Ordinal), "terminal fixture readiness", TestContext.Current.CancellationToken);
        await terminal.SendAsync("x");
        await terminal.WaitAsync(text => text.Contains("KEY:x:100x25", StringComparison.Ordinal), "first key", TestContext.Current.CancellationToken);
        await terminal.ResizeAsync(110, 30);
        await terminal.SendAsync("y");
        await terminal.WaitAsync(text => text.Contains("KEY:y:110x30", StringComparison.Ordinal), "key after resize", TestContext.Current.CancellationToken);
        await terminal.SendAsync("q");
        int exit = await terminal.WaitForExitAsync(TestContext.Current.CancellationToken);
        Assert.True(exit == 0, $"Terminal fixture exited {exit}.\n{terminal.Diagnostic()}");
    }

    [Fact]
    public async Task Pseudo_terminal_exit_wait_obeys_cancellation_for_a_running_child()
    {
        string file = OperatingSystem.IsWindows() ? "BuildPane.FakeListener.exe" : "BuildPane.FakeListener";
        await using var terminal = PseudoTerminal.Start(Path.Combine(AppContext.BaseDirectory, file), ["--terminal"], new Dictionary<string, string?>(), 100, 25);
        await terminal.WaitAsync(text => text.Contains("TERMINAL READY", StringComparison.Ordinal), "terminal fixture readiness", TestContext.Current.CancellationToken);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => terminal.WaitForExitAsync(cancellation.Token).WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        Assert.IsAssignableFrom<OperationCanceledException>(exception.InnerException);
        Assert.Contains("TERMINAL READY", exception.Message);
        Assert.False(terminal.HasExited);
        await terminal.SendAsync("q");
        Assert.Equal(0, await terminal.WaitForExitAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Pseudo_terminal_resolves_an_executable_from_path()
    {
        await using var terminal = PseudoTerminal.Start("dotnet", ["--version"], new Dictionary<string, string?>(), 80, 24);
        await terminal.WaitAsync(text => System.Text.RegularExpressions.Regex.IsMatch(text, @"\d+\.\d+\.\d+"), "dotnet version", TestContext.Current.CancellationToken);
        Assert.Equal(0, await terminal.WaitForExitAsync(TestContext.Current.CancellationToken));
    }
}
