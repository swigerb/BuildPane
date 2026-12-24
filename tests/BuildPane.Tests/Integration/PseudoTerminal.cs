using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace BuildPane.Tests.Integration;

internal sealed class PseudoTerminal : IAsyncDisposable
{
    private readonly Process? process;
    private readonly int processId;
    private readonly TerminalScreen screen;
    private readonly ConcurrentQueue<string> errors = new();
    private readonly Task reader;
    private readonly Task errorReader;
    private readonly Func<int, int, Task>? resize;
    private readonly Action? close;
    private readonly Action? release;
    private readonly Func<int>? exitCode;
    private readonly Func<bool>? exited;
    private readonly Func<CancellationToken, Task>? wait;
    private readonly Action? kill;
    private int disposed;
    private readonly Func<string, Task> send;
    private readonly bool windows;
    private readonly StringBuilder raw = new();

    private PseudoTerminal(Process? process, int processId, int width, int height, Func<string, Task> send, Func<int, int, Task>? resize, Action? close, Stream output, bool windows, Action? release = null, Func<int>? exitCode = null, Func<bool>? exited = null, Func<CancellationToken, Task>? wait = null, Action? kill = null)
    {
        this.process = process;
        this.processId = processId;
        this.send = send;
        this.resize = resize;
        this.close = close;
        this.release = release;
        this.exitCode = exitCode;
        this.exited = exited;
        this.wait = wait;
        this.kill = kill;
        this.windows = windows;
        screen = new(width, height);
        reader = Task.Run(async () =>
        {
            try
            {
                var bytes = new byte[4096];
                var decoder = Encoding.UTF8.GetDecoder();
                var chars = new char[4096];
                while (true)
                {
                    int count = await output.ReadAsync(bytes);
                    if (count == 0) break;
                    int length = decoder.GetChars(bytes, 0, count, chars, 0);
                    lock (raw) { if (raw.Length + length > 16384) raw.Remove(0, raw.Length - 8192); raw.Append(chars, 0, length); }
                    screen.Write(chars.AsSpan(0, length));
                }
            }
            catch (Exception exception) when (exception is IOException or ObjectDisposedException) { }
        });
        errorReader = windows ? Task.CompletedTask : Task.Run(async () =>
        {
            while (await process!.StandardError.ReadLineAsync() is string line) errors.Enqueue(line);
        });
    }

    internal static PseudoTerminal Start(string file, string[] arguments, IReadOnlyDictionary<string, string?> environment, int width = 120, int height = 40)
    {
        if (OperatingSystem.IsWindows()) return Windows.Start(file, arguments, environment, width, height);
        string script = Path.Combine(AppContext.BaseDirectory, "Fixtures", "terminal.py");
        var start = new ProcessStartInfo("python3") { UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
        start.ArgumentList.Add(script);
        start.ArgumentList.Add(file);
        start.ArgumentList.Add(width.ToString(System.Globalization.CultureInfo.InvariantCulture));
        start.ArgumentList.Add(height.ToString(System.Globalization.CultureInfo.InvariantCulture));
        foreach (string argument in arguments) start.ArgumentList.Add(argument);
        start.Environment["TERM"] = "xterm-256color";
        start.Environment.Remove("CI");
        start.Environment.Remove("GITHUB_ACTIONS");
        foreach (var pair in environment) start.Environment[pair.Key] = pair.Value;
        Process process = Process.Start(start)!;
        return new(process, process.Id, width, height, async value => { await process.StandardInput.WriteLineAsync("k" + value); await process.StandardInput.FlushAsync(); },
            async (w, h) => { await process.StandardInput.WriteLineAsync(FormattableString.Invariant($"r{w},{h}")); await process.StandardInput.FlushAsync(); },
            null, process.StandardOutput.BaseStream, false);
    }

    internal string Text => screen.Text;
    internal bool HasExited => exited?.Invoke() ?? process!.HasExited;
    internal int ExitCode => exitCode?.Invoke() ?? process!.ExitCode;
    internal Task SendAsync(string key) => send(key);
    internal async Task ResizeAsync(int width, int height)
    {
        screen.Resize(width, height);
        if (resize is not null) await resize(width, height);
    }

    internal async Task WaitAsync(Func<string, bool> condition, string label, CancellationToken cancellationToken = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, TestContext.Current.CancellationToken);
        linked.CancelAfter(TimeSpan.FromSeconds(45));
        try
        {
            while (!condition(Text))
            {
                if (HasExited)
                {
                    release?.Invoke();
                    await reader.WaitAsync(linked.Token);
                    if (condition(Text)) return;
                    throw new InvalidOperationException($"Terminal exited with {ExitCode} waiting for {label}.\n{Diagnostic()}");
                }
                await Task.Delay(25, linked.Token);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && !TestContext.Current.CancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"Screen did not show {label}.\n{Diagnostic()}");
        }
    }

    internal async Task<int> WaitForExitAsync(CancellationToken cancellationToken = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, TestContext.Current.CancellationToken);
        linked.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            if (wait is not null) await wait(linked.Token);
            else await process!.WaitForExitAsync(linked.Token);
            release?.Invoke();
            await reader.WaitAsync(linked.Token);
            if (!windows) await errorReader.WaitAsync(linked.Token);
            return ExitCode;
        }
        catch (Exception exception)
        {
            throw new InvalidOperationException("Could not finish the pseudo-terminal.\n" + Diagnostic(), exception);
        }
    }

    internal string Diagnostic()
    {
        bool ended = Volatile.Read(ref disposed) != 0;
        lock (raw) return $"Process: {processId}, exited: {(ended ? "disposed" : HasExited)}, reader: {reader.Status}\nScreen:\n{Text}\nErrors:\n{string.Join('\n', errors)}\nRaw: {raw.ToString().Replace("\e", "<ESC>", StringComparison.Ordinal)}";
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        try
        {
            if (!HasExited)
            {
                if (windows)
                {
                    if (kill is not null) kill();
                }
                else
                {
                    try { await process!.StandardInput.WriteLineAsync("q"); await process.StandardInput.FlushAsync(); } catch (IOException) { }
                    try { await process!.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)); } catch (TimeoutException) { process!.Kill(true); }
                }
            }
        }
        finally
        {
            close?.Invoke();
            process?.Dispose();
        }
    }

    private static class Windows
    {
        private const uint ExtendedStartup = 0x00080000, CreateUnicode = 0x00000400;
        private const int ProcThreadAttributePseudoconsole = 0x00020016;
        private const int PipeBuffer = 65536;
        [StructLayout(LayoutKind.Sequential)] private struct Size { public short X, Y; }
        [StructLayout(LayoutKind.Sequential)] private struct ProcessInfo { public IntPtr Process, Thread; public int Id, ThreadId; }
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] private struct Startup
        {
            public int Size; public string? Reserved; public string? Desktop; public string? Title;
            public int X, Y, Width, Height, XCount, YCount, Fill, Flags; public short ShowWindow, Reserved2;
            public IntPtr Reserved3, Input, Output, Error; public IntPtr Attributes;
        }
        [StructLayout(LayoutKind.Sequential)] private struct Security { public int Size; public IntPtr Descriptor; public int Inherit; }
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool CreatePipe(out IntPtr read, out IntPtr write, ref Security security, int size);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool CloseHandle(IntPtr handle);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GetExitCodeProcess(IntPtr handle, out int exitCode);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern int CreatePseudoConsole(Size size, IntPtr input, IntPtr output, uint flags, out IntPtr console);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern int ResizePseudoConsole(IntPtr console, Size size);
        [DllImport("kernel32.dll")] private static extern void ClosePseudoConsole(IntPtr console);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool InitializeProcThreadAttributeList(IntPtr list, int count, int flags, ref IntPtr size);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool UpdateProcThreadAttribute(IntPtr list, uint flags, IntPtr attribute, IntPtr value, IntPtr size, IntPtr previous, IntPtr returnSize);
        [DllImport("kernel32.dll")] private static extern void DeleteProcThreadAttributeList(IntPtr list);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool CreateProcessW(string? application, string command, IntPtr processSecurity, IntPtr threadSecurity, bool inherit, uint flags, IntPtr environment, string? directory, ref Startup startup, out ProcessInfo process);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool TerminateProcess(IntPtr process, uint code);

        internal static PseudoTerminal Start(string file, string[] arguments, IReadOnlyDictionary<string, string?> environment, int width, int height)
        {
            var security = new Security { Size = Marshal.SizeOf<Security>(), Inherit = 0 };
            if (!CreatePipe(out IntPtr inputRead, out IntPtr inputWrite, ref security, PipeBuffer))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            if (!CreatePipe(out IntPtr outputRead, out IntPtr outputWrite, ref security, PipeBuffer))
            {
                int failure = Marshal.GetLastWin32Error();
                CloseHandle(inputRead); CloseHandle(inputWrite);
                throw new Win32Exception(failure);
            }
            IntPtr console = IntPtr.Zero, attributes = IntPtr.Zero, environmentBlock = IntPtr.Zero;
            ProcessInfo child = default;
            try
            {
                int error = CreatePseudoConsole(new() { X = (short)width, Y = (short)height }, inputRead, outputWrite, 0, out console);
                if (error != 0) throw new Win32Exception(error);
                CloseHandle(inputRead); inputRead = IntPtr.Zero; CloseHandle(outputWrite); outputWrite = IntPtr.Zero;
                IntPtr size = IntPtr.Zero;
                InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref size);
                attributes = Marshal.AllocHGlobal(size);
                bool initialized = InitializeProcThreadAttributeList(attributes, 1, 0, ref size);
                bool updated = initialized && UpdateProcThreadAttribute(attributes, 0, (IntPtr)ProcThreadAttributePseudoconsole, console, (IntPtr)IntPtr.Size, IntPtr.Zero, IntPtr.Zero);
                int attributeError = Marshal.GetLastWin32Error();
                if (!initialized || !updated)
                    throw new Win32Exception(attributeError);
                var startup = new Startup { Size = Marshal.SizeOf<Startup>(), Attributes = attributes, Flags = 0x100 };
                if (Marshal.OffsetOf<Startup>("Attributes").ToInt64() != (IntPtr.Size == 8 ? 104 : 68))
                    throw new InvalidOperationException($"Bad startup layout {Marshal.OffsetOf<Startup>("Attributes")} / {startup.Size}");
                var env = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
                foreach (System.Collections.DictionaryEntry item in Environment.GetEnvironmentVariables()) env[(string)item.Key] = (string?)item.Value;
                env["TERM"] = "xterm-256color"; env.Remove("CI"); env.Remove("GITHUB_ACTIONS");
                foreach (var pair in environment) env[pair.Key] = pair.Value;
                string block = string.Concat(env.Where(pair => pair.Value is not null).OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase).Select(pair => pair.Key + "=" + pair.Value + '\0')) + '\0';
                environmentBlock = Marshal.StringToHGlobalUni(block);
                string command = Quote(file) + string.Concat(arguments.Select(value => " " + Quote(value)));
                if (!CreateProcessW(null, command, IntPtr.Zero, IntPtr.Zero, false, ExtendedStartup | CreateUnicode, environmentBlock, null, ref startup, out child))
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                CloseHandle(child.Thread);
                var input = new Microsoft.Win32.SafeHandles.SafeFileHandle(inputWrite, true);
                var output = new Microsoft.Win32.SafeHandles.SafeFileHandle(outputRead, true);
                var writer = new FileStream(input, FileAccess.Write, PipeBuffer, false);
                var reader = new FileStream(output, FileAccess.Read, PipeBuffer, false);
                IntPtr ownedConsole = console, ownedAttributes = attributes;
                int released = 0;
                void Release() { if (Interlocked.Exchange(ref released, 1) == 0) ClosePseudoConsole(ownedConsole); }
                int Exit() => GetExitCodeProcess(child.Process, out int code) ? code : throw new Win32Exception(Marshal.GetLastWin32Error());
                async Task Wait(CancellationToken token)
                {
                    while (true)
                    {
                        token.ThrowIfCancellationRequested();
                        uint result = WaitForSingleObject(child.Process, 0);
                        if (result == 0) return;
                        if (result != 258) throw new Win32Exception(Marshal.GetLastWin32Error());
                        await Task.Delay(25, token);
                    }
                }
                void Kill()
                {
                    try { using var process = Process.GetProcessById(child.Id); process.Kill(true); }
                    catch (ArgumentException) { _ = TerminateProcess(child.Process, 1); }
                }
                return new(null, child.Id, width, height, async value => { byte[] bytes = Encoding.UTF8.GetBytes(value); await writer.WriteAsync(bytes); await writer.FlushAsync(); },
                    (w, h) => { int code = ResizePseudoConsole(ownedConsole, new() { X = (short)w, Y = (short)h }); if (code != 0) throw new Win32Exception(code); return Task.CompletedTask; },
                    () => { Release(); writer.Dispose(); reader.Dispose(); DeleteProcThreadAttributeList(ownedAttributes); Marshal.FreeHGlobal(ownedAttributes); CloseHandle(child.Process); },
                    reader, true, Release, Exit, () => Exit() != 259, Wait, Kill);
            }
            catch
            {
                if (child.Process != IntPtr.Zero) { _ = TerminateProcess(child.Process, 1); CloseHandle(child.Process); }
                if (console != IntPtr.Zero) ClosePseudoConsole(console);
                if (attributes != IntPtr.Zero) { DeleteProcThreadAttributeList(attributes); Marshal.FreeHGlobal(attributes); }
                if (inputWrite != IntPtr.Zero) CloseHandle(inputWrite);
                if (outputRead != IntPtr.Zero) CloseHandle(outputRead);
                throw;
            }
            finally
            {
                if (environmentBlock != IntPtr.Zero) Marshal.FreeHGlobal(environmentBlock);
                if (inputRead != IntPtr.Zero) CloseHandle(inputRead);
                if (outputWrite != IntPtr.Zero) CloseHandle(outputWrite);
            }
        }

        private static string Quote(string value)
        {
            var output = new StringBuilder("\"");
            int slashes = 0;
            foreach (char c in value)
            {
                if (c == '\\') { slashes++; continue; }
                if (c == '"') output.Append('\\', slashes * 2 + 1).Append(c);
                else output.Append('\\', slashes).Append(c);
                slashes = 0;
            }
            return output.Append('\\', slashes * 2).Append('"').ToString();
        }
    }
}
