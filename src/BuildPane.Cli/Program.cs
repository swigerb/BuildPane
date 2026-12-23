using System.Reflection;
using Spectre.Console.Cli;

var app = new CommandApp();
app.Configure(config =>
{
    string version = typeof(Program).Assembly
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "unknown";
    config.SetApplicationName("buildpane");
    config.SetApplicationVersion(version.Split('+')[0]);
});

return await app.RunAsync(args);
