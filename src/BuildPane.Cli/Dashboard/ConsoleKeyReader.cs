using System.Runtime.InteropServices;

namespace BuildPane.Cli.Dashboard;

public sealed class ConsoleKeyReader : IKeyReader
{
    private struct PollFd { public int Fd; public short Events; public short Revents; }

    [DllImport("libc", EntryPoint = "poll", SetLastError = true)]
    private static extern int Poll(ref PollFd fd, nuint count, int timeout);

    public bool TryReadKey(out ConsoleKeyInfo key)
    {
        key = default;
        if (!OperatingSystem.IsWindows())
        {
            var input = new PollFd { Fd = 0, Events = 1 };
            if (Poll(ref input, 1, 0) > 0 && (input.Revents & 0x38) != 0) return false;
        }
        if (Console.IsInputRedirected)
        {
            return false;
        }

        try
        {
            if (!Console.KeyAvailable)
            {
                return false;
            }

            key = Console.ReadKey(intercept: true);
            return true;
        }
        catch (Exception exception) when (exception is InvalidOperationException or IOException)
        {
            return false;
        }
    }
}
