using System.Runtime.InteropServices;

namespace BuildPane.Cli.Composition;

public sealed class ShutdownSignals : IDisposable
{
    private readonly CancellationTokenSource force = new();
    private readonly CancellationTokenSource actions = new();
    private readonly TaskCompletionSource completed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private ConsoleHandler? handler;
    private int disposed;
    private bool ownsConsole;

    internal CancellationToken Token => force.Token;
    internal CancellationToken Actions => actions.Token;

    internal void Force()
    {
        try
        {
            try { force.Cancel(); }
            finally { actions.Cancel(); }
        }
        catch (ObjectDisposedException) when (Volatile.Read(ref disposed) != 0) { }
    }

    internal void RegisterWindowsConsole(Action terminate)
    {
        if (!OperatingSystem.IsWindows()) return;
        if (GetConsoleWindow() == IntPtr.Zero)
        {
            if (AllocConsole()) ownsConsole = true;
            else if (Marshal.GetLastPInvokeError() != 5) throw new System.ComponentModel.Win32Exception();
            IntPtr window = GetConsoleWindow();
            if (window != IntPtr.Zero) ShowWindow(window, 0);
        }
        handler = control => HandleWindowsConsole(control, terminate, completed.Task);
        if (!SetConsoleCtrlHandler(handler, true)) throw new System.ComponentModel.Win32Exception();
    }

    internal void Complete() => completed.TrySetResult();

    internal static bool HandleWindowsConsole(uint control, Action terminate, Task completed)
    {
        if (control is not (2 or 5 or 6)) return false;
        try { terminate(); }
        catch (IOException) { }
        completed.Wait(TimeSpan.FromSeconds(control == 2 ? 4 : 15));
        return true;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        if (handler is not null && OperatingSystem.IsWindows()) SetConsoleCtrlHandler(handler, false);
        force.Dispose();
        actions.Dispose();
        if (ownsConsole && OperatingSystem.IsWindows()) FreeConsole();
    }

    private delegate bool ConsoleHandler(uint control);

    [DllImport("kernel32.dll", EntryPoint = "SetConsoleCtrlHandler", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetConsoleCtrlHandler(ConsoleHandler handler, [MarshalAs(UnmanagedType.Bool)] bool add);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr GetConsoleWindow();
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool AllocConsole();
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool FreeConsole();
    [DllImport("user32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool ShowWindow(IntPtr window, int command);
}
