namespace BuildPane.Cli.Dashboard;

public sealed class ConsoleKeyReader : IKeyReader
{
    public bool TryReadKey(out ConsoleKeyInfo key)
    {
        key = default;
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
        catch (InvalidOperationException)
        {
            return false;
        }
    }
}
