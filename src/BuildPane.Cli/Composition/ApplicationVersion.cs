using System.Reflection;
using BuildPane.Core.Models;

namespace BuildPane.Cli.Composition;

internal static class ApplicationVersion
{
    internal static string Value { get; } = typeof(ApplicationVersion).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
        .InformationalVersion.Split('+')[0] ?? "unknown";

    internal static LaunchCommand Launch()
    {
        string executable = Environment.ProcessPath ?? "dotnet";
        string name = Path.GetFileNameWithoutExtension(executable);
        return name.Equals("dotnet", StringComparison.OrdinalIgnoreCase)
            ? new(executable, [Path.Combine(AppContext.BaseDirectory, typeof(ApplicationVersion).Assembly.GetName().Name + ".dll")]) : new(executable, []);
    }
}
