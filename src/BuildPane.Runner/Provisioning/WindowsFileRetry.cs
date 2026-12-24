namespace BuildPane.Runner.Provisioning;

internal static class WindowsFileRetry
{
    internal static async Task RunAsync(Action action, CancellationToken cancellationToken)
    {
        for (int attempt = 0; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try { action(); return; }
            catch (Exception error) when (IsTransient(error) && attempt < 4)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(50 * (1 << attempt)), cancellationToken);
            }
        }
    }

    internal static bool IsTransient(Exception error) => OperatingSystem.IsWindows() &&
        (error is IOException or UnauthorizedAccessException) && (error.HResult & 0xffff) is 5 or 32 or 33;
}
