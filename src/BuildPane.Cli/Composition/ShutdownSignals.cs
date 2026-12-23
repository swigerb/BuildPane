namespace BuildPane.Cli.Composition;

public sealed class ShutdownSignals : IDisposable
{
    private readonly CancellationTokenSource force = new();

    internal CancellationToken Token => force.Token;

    internal void Force() => force.Cancel();

    public void Dispose() => force.Dispose();
}
