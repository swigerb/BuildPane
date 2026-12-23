using BuildPane.Cli.Commands;
using BuildPane.Cli.Composition;
using Microsoft.Extensions.DependencyInjection;
using Spectre.Console.Cli;

var services = new ServiceCollection().AddBuildPane();
var signals = new ShutdownSignals();
services.AddSingleton(signals);
var app = new CommandApp<WatchCommand>(new TypeRegistrar(services));
app.Configure(CommandConfiguration.Configure);

using var cancellation = new CancellationTokenSource();
Console.CancelKeyPress += (_, eventArgs) =>
{
    eventArgs.Cancel = true;
    if (cancellation.IsCancellationRequested) signals.Force();
    else cancellation.Cancel();
};
return await app.RunAsync(args, cancellation.Token);
