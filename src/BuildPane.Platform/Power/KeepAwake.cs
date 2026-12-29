using System.ComponentModel;
using System.Runtime.InteropServices;
using BuildPane.Core.Abstractions;

namespace BuildPane.Platform.Power;

/// <summary>
/// A power request on Windows. Elsewhere the system's own helper runs <c>cat</c>, which ends as soon as its input is closed,
/// so nothing stays behind when this process is killed.
/// </summary>
public sealed class KeepAwake(IProcessRunner processes) : IKeepAwake, IDisposable
{
    private const string Reason = "A GitHub Actions job is running";
    private readonly SemaphoreSlim gate = new(1, 1);
    private bool current;
    private bool restarted;
    private IProcessPipe? helper;
    private IntPtr request;

    public async ValueTask<string?> SetAsync(bool awake)
    {
        await gate.WaitAsync();
        try
        {
            if (current == awake)
            {
                if (!awake || helper is not { Completion.IsCompleted: true }) return null;
                // Someone can have ended it, so it is started again, but only once for a job: it can also be a slow refusal.
                if (restarted)
                {
                    string ended = Message((await helper.Completion).Error);
                    await helper.DisposeAsync();
                    helper = null;
                    return ended;
                }
                restarted = true;
            }
            else restarted = false;
            current = awake;
            if (OperatingSystem.IsWindows()) return awake ? Request() : Release();
            if (helper is not null) { await helper.DisposeAsync(); helper = null; }
            // Ctrl+C in the terminal lets the job finish, so it must not end the helper.
            if (!awake || Helper(OperatingSystem.IsMacOS(), OperatingSystem.IsLinux()) is not { } spec) return null;
            IProcessPipe started;
            try { started = processes.StartPipe(spec with { OwnSession = true }); }
            // Not every Linux has systemd.
            catch (Exception error) when (error is Win32Exception or NotSupportedException or IOException) { return null; }
            // A helper that was refused ends at once.
            string message;
            try { message = Message((await started.Completion.WaitAsync(TimeSpan.FromMilliseconds(500))).Error); }
            catch (TimeoutException) { helper = started; return null; }
            await started.DisposeAsync();
            return message;
        }
        finally { gate.Release(); }
    }

    private static string Message(string error) => error.Trim() is { Length: > 0 } message ? message : "The helper that keeps it awake ended.";

    public void Dispose()
    {
        if (OperatingSystem.IsWindows()) Release();
        gate.Dispose();
    }

    /// <summary>Only the idle lock: the one for sleep would also refuse the Sleep that the user chooses.</summary>
    internal static ProcessSpec? Helper(bool mac, bool linux) =>
        mac ? new("caffeinate", ["-i", "cat"])
        : linux ? new("systemd-inhibit", ["--what=idle", "--mode=block", "--who=BuildPane", "--why=" + Reason, "cat"])
        : null;

    private string? Request()
    {
        IntPtr text = Marshal.StringToHGlobalUni(Reason);
        try
        {
            var context = new ReasonContext { Flags = 1, Reason = text };
            IntPtr created = PowerCreateRequest(ref context);
            if (created is 0 or -1) return new Win32Exception(Marshal.GetLastPInvokeError()).Message;
            request = created;
            // Execution keeps this process running on PCs with Modern Standby once the screen is off. Older Windows doesn't know it.
            PowerSetRequest(created, ExecutionRequired);
            if (PowerSetRequest(created, SystemRequired)) return null;
            string message = new Win32Exception(Marshal.GetLastPInvokeError()).Message;
            Release();
            return message;
        }
        finally { Marshal.FreeHGlobal(text); }
    }

    private string? Release()
    {
        // Closing the request takes back everything that was asked with it.
        if (request != 0) CloseHandle(request);
        request = 0;
        return null;
    }

    private const int SystemRequired = 1;
    private const int ExecutionRequired = 3;

    /// <summary>REASON_CONTEXT with a simple text. The two unused fields give the union its full size.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct ReasonContext
    {
        public uint Version;
        public uint Flags;
        public IntPtr Reason;
        private readonly IntPtr unused1;
        private readonly IntPtr unused2;
    }

    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr PowerCreateRequest(ref ReasonContext context);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool PowerSetRequest(IntPtr request, int type);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool CloseHandle(IntPtr handle);
}
