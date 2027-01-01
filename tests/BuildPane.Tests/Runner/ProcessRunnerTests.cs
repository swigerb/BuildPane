using BuildPane.Core.Abstractions;
using BuildPane.Runner.Processes;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using ProcessOutputLine = BuildPane.Core.Abstractions.ProcessOutputLine;

namespace BuildPane.Tests.Runner;

public sealed class ProcessRunnerTests
{
    [Fact]
    public async Task Output_of_gh_is_utf8_whatever_the_console_uses()
    {
        string folder = Directory.CreateTempSubdirectory("buildpane-").FullName;
        try
        {
            string text = Path.Combine(folder, "text.txt"), script = Path.Combine(folder, OperatingSystem.IsWindows() ? "gh.cmd" : "gh");
            await File.WriteAllBytesAsync(text, System.Text.Encoding.UTF8.GetBytes("gr\u00f6\u00dfe \u2713"), TestContext.Current.CancellationToken);
            await File.WriteAllTextAsync(script, OperatingSystem.IsWindows() ? "@type \"%~dp0text.txt\"\r\n" : "#!/bin/sh\ncat \"$(dirname \"$0\")/text.txt\"\n", TestContext.Current.CancellationToken);
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            ProcessResult result = await new ProcessRunner().RunAsync(new(script, []), TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
            Assert.Equal("gr\u00f6\u00dfe \u2713", result.StandardOutput.Trim());
        }
        finally { Directory.Delete(folder, true); }
    }

    [Fact]
    public async Task Windowless_parent_interrupts_real_fake_listener()
    {
        if (!OperatingSystem.IsWindows()) return;
        string root = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        Process? parent = null;
        try
        {
            string assembly = Path.Combine(AppContext.BaseDirectory, "BuildPane.Tests.dll");
            string fake = Path.Combine(AppContext.BaseDirectory, "BuildPane.FakeListener.dll");
            if (!File.Exists(fake)) fake = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "BuildPane.FakeListener", "release", "BuildPane.FakeListener.dll"));
            string runtime = Path.Combine(AppContext.BaseDirectory, "BuildPane.Tests.runtimeconfig.json");
            var info = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (string arg in new[] { assembly }) info.ArgumentList.Add(arg);
            info.Environment["BUILDPANE_WINDOWLESS_PARENT"] = root;
            info.Environment["BUILDPANE_WINDOWLESS_FAKE"] = fake;
            info.Environment["BUILDPANE_WINDOWLESS_RUNTIME"] = runtime;
            parent = Process.Start(info)!;
            await WaitForFile(Path.Combine(root, "started"), 10);
            File.WriteAllText(Path.Combine(root, "signal"), "go");
            await WaitForFile(Path.Combine(root, "result"), 10);
            Assert.Equal("True", File.ReadAllText(Path.Combine(root, "result")));
            await parent.WaitForExitAsync(TestContext.Current.CancellationToken);
            Assert.True(parent.ExitCode == 0, File.Exists(Path.Combine(root, "error")) ? File.ReadAllText(Path.Combine(root, "error")) :
                await parent.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken));
            Assert.True(File.Exists(Path.Combine(root, "interrupted")));
        }
        finally
        {
            if (parent is not null && !parent.HasExited) parent.Kill(true);
            parent?.Dispose();
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    private static async Task WaitForFile(string file, int seconds)
    {
        for (int i = 0; i < seconds * 20; i++)
        {
            if (File.Exists(file)) return;
            await Task.Delay(50, TestContext.Current.CancellationToken);
        }
        Assert.True(File.Exists(file), "Missing " + file);
    }

    [Fact]
    public async Task Captures_arguments_and_environment_without_a_shell()
    {
        var runner = new ProcessRunner();
        string executable = OperatingSystem.IsWindows() ? "cmd.exe" : "/bin/sh";
        string[] arguments = OperatingSystem.IsWindows() ? ["/c", "echo %BUILDPANE_TEST%"] : ["-c", "echo \"$BUILDPANE_TEST\""];
        ProcessResult result = await runner.RunAsync(new(executable, arguments) { Environment = new Dictionary<string, string?> { ["BUILDPANE_TEST"] = "hello" } }, TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Assert.Equal(0, result.ExitCode);
        Assert.Equal("hello", result.StandardOutput.Trim());
    }

    internal static class WindowlessParent
    {
        [ModuleInitializer]
        internal static void Initialize()
        {
            string? root = Environment.GetEnvironmentVariable("BUILDPANE_WINDOWLESS_PARENT");
            if (root is null) return;
            try
            {
                var runner = new ProcessRunner();
                var child = runner.Start(new(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet",
                    ["exec", "--runtimeconfig", Environment.GetEnvironmentVariable("BUILDPANE_WINDOWLESS_RUNTIME")!,
                        Environment.GetEnvironmentVariable("BUILDPANE_WINDOWLESS_FAKE")!, "run", "--scenario", "drain", "--state-directory", root]));
                Task read = Task.Run(async () => { await foreach (var line in child.ReadOutputAsync()) { if (line.Text.Contains("Running job:", StringComparison.Ordinal)) File.WriteAllText(Path.Combine(root, "started"), "yes"); } });
                for (int i = 0; i < 200 && !File.Exists(Path.Combine(root, "started")); i++) Thread.Sleep(50);
                for (int i = 0; i < 200 && !File.Exists(Path.Combine(root, "signal")); i++) Thread.Sleep(50);
                bool interrupted = child.Interrupt();
                File.WriteAllText(Path.Combine(root, "result"), interrupted.ToString());
                child.Completion.WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
                child.DisposeAsync().AsTask().GetAwaiter().GetResult();
                Environment.Exit(0);
            }
            catch (Exception e)
            {
                File.WriteAllText(Path.Combine(root, "error"), e.ToString());
                Environment.Exit(1);
            }
        }
    }

    [Fact]
    public async Task Windows_children_do_not_open_error_dialogs_when_interrupted_while_loading()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows error dialogs only.");
        await using IManagedProcess child = new ProcessRunner().Start(new("cmd.exe", ["/c", "ping -n 30 127.0.0.1"]));
        using Process process = Process.GetProcessById(child.Id);
        const int hardErrorMode = 12;
        Assert.Equal(0, NtQueryInformationProcess(process.Handle, hardErrorMode, out uint mode, sizeof(uint), out _));
        Assert.Equal(0u, mode & 1); // Windows stores this bit inverted: 1 means show dialogs.
    }

    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(IntPtr process, int kind, out uint value, int size, out int returned);

    [Fact]
    public async Task Managed_process_streams_and_completes()
    {
        var runner = new ProcessRunner();
        string executable = OperatingSystem.IsWindows() ? "cmd.exe" : "/bin/sh";
        string[] arguments = OperatingSystem.IsWindows() ? ["/c", "echo managed"] : ["-c", "echo managed"];
        await using IManagedProcess child = runner.Start(new(executable, arguments));
        List<string> lines = [];
        await foreach (ProcessOutputLine line in child.ReadOutputAsync(TestContext.Current.CancellationToken)) lines.Add(line.Text);
        Assert.Equal(0, await child.Completion.WaitAsync(TestContext.Current.CancellationToken));
        Assert.Contains("managed", lines);
    }
}
