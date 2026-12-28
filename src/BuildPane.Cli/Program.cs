using BuildPane.Cli.Commands;
using BuildPane.Cli.Composition;
using Microsoft.Extensions.DependencyInjection;
using Spectre.Console.Cli;
using System.Runtime.InteropServices;

var services = new ServiceCollection().AddBuildPane();
using var signals = new ShutdownSignals();
services.AddSingleton(signals);
var app = new CommandApp<WatchCommand>(new TypeRegistrar(services));
app.Configure(config => CommandConfiguration.Configure(config, args));

using var cancellation = new CancellationTokenSource();
void Terminate(PosixSignalContext context) { context.Cancel = true; try { cancellation.Cancel(); } finally { signals.Force(); } }
using var term = OperatingSystem.IsWindows() ? null : PosixSignalRegistration.Create(PosixSignal.SIGTERM, Terminate);
using var hup = OperatingSystem.IsWindows() ? null : PosixSignalRegistration.Create(PosixSignal.SIGHUP, Terminate);
if (OperatingSystem.IsWindows() && (args.Length == 0 || args[0] is "daemon" or "watch" || args[0].StartsWith('-')))
    signals.RegisterWindowsConsole(() => { try { signals.Force(); } finally { cancellation.Cancel(); } });
Console.CancelKeyPress += (_, eventArgs) =>
{
    eventArgs.Cancel = true;
    if (cancellation.IsCancellationRequested) signals.Force();
    else cancellation.Cancel();
};
try { return await app.RunAsync(args, cancellation.Token); }
finally { signals.Complete(); }
