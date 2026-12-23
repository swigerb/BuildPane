namespace BuildPane.Cli.Dashboard;

public interface IKeyReader
{
    bool TryReadKey(out ConsoleKeyInfo key);
}
