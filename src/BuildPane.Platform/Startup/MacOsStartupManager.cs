using System.Runtime.InteropServices;
using System.Text;
using System.Xml.Linq;
using BuildPane.Core.Abstractions;
using BuildPane.Core.Models;

namespace BuildPane.Platform.Startup;

public sealed class MacOsStartupManager(IProcessRunner processes, IAppPaths paths, LaunchCommand launch, string? userHome = null) : IStartupManager
{
    public IReadOnlyList<StartupMode> SupportedModes => [StartupMode.Background];
    private string DirectoryPath => Path.Combine(StartupHelpers.Home(userHome), "Library", "LaunchAgents");
    private string PlistPath => Path.Combine(DirectoryPath, StartupHelpers.Label + ".plist");

    public async Task EnableAsync(StartupMode mode, CancellationToken cancellationToken = default)
    {
        if (mode != StartupMode.Background) throw new BuildPaneException("macOS startup supports only --mode background.");
        paths.EnsureCreated();
        StartupHelpers.PrivateDirectory(DirectoryPath);
        var current = await StartupHelpers.RunAsync(processes, "launchctl", ["print", Domain + "/" + StartupHelpers.Label], cancellationToken, optional: true);
        string plist = BuildPlist(launch);
        if (current.ExitCode == 0 && current.StandardOutput.Contains("state = running", StringComparison.Ordinal) &&
            File.Exists(PlistPath) && await File.ReadAllTextAsync(PlistPath, cancellationToken) != plist)
            throw new BuildPaneException("Startup configuration changed, but the running daemon was not restarted. Run 'buildpane stop', then 'buildpane startup enable' to apply it.");
        await StartupHelpers.RunAsync(processes, "launchctl", ["enable", Domain + "/" + StartupHelpers.Label], cancellationToken, optional: true);
        string file = PlistPath + "." + Guid.NewGuid().ToString("N");
        try
        {
            await File.WriteAllTextAsync(file, plist, cancellationToken);
            File.Move(file, PlistPath, true);
            if (current.ExitCode == 0 && current.StandardOutput.Contains("state = running", StringComparison.Ordinal))
                return;
            if (current.ExitCode == 0)
                await StartupHelpers.RunAsync(processes, "launchctl", ["bootout", Domain + "/" + StartupHelpers.Label], cancellationToken, optional: true);
            await StartupHelpers.RunAsync(processes, "launchctl", ["bootstrap", Domain, PlistPath], cancellationToken);
        }
        finally { if (File.Exists(file)) File.Delete(file); }
    }

    public async Task DisableAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (File.Exists(PlistPath))
        {
            await StartupHelpers.RunAsync(processes, "launchctl", ["disable", Domain + "/" + StartupHelpers.Label], cancellationToken, optional: true);
            File.Delete(PlistPath);
        }
    }

    public async Task<StartupStatus> GetStatusAsync(CancellationToken cancellationToken = default)
    {
        if (!File.Exists(PlistPath)) return new StartupStatus(false, null, true);
        var status = await StartupHelpers.RunAsync(processes, "launchctl", ["print", Domain + "/" + StartupHelpers.Label], cancellationToken, optional: true);
        bool active = status.ExitCode == 0 && status.StandardOutput.Contains("state = running", StringComparison.Ordinal);
        return new StartupStatus(true, StartupMode.Background, active, active ? null : "The launch agent exists but is not running.");
    }

    private static string Domain => "gui/" + (OperatingSystem.IsMacOS() ? GetUid().ToString(System.Globalization.CultureInfo.InvariantCulture) :
        Environment.GetEnvironmentVariable("UID") ?? "0");

    internal static string BuildPlist(LaunchCommand launch)
    {
        var arguments = new XElement("array", StartupHelpers.Command(launch, "daemon").Select(x => new XElement("string", x)));
        var environment = new XElement("dict");
        foreach (var (key, value) in StartupHelpers.ServiceEnvironmentValues())
        {
            environment.Add(new XElement("key", key), new XElement("string", value));
        }
        var dict = new XElement("dict",
            new XElement("key", "Label"), new XElement("string", StartupHelpers.Label),
            new XElement("key", "ProgramArguments"), arguments,
            new XElement("key", "RunAtLoad"), new XElement("true"),
            new XElement("key", "KeepAlive"), new XElement("dict", new XElement("key", "SuccessfulExit"), new XElement("false")),
            new XElement("key", "ExitTimeOut"), new XElement("integer", "45"),
            new XElement("key", "ThrottleInterval"), new XElement("integer", "10"),
            new XElement("key", "ProcessType"), new XElement("string", "Standard"),
            new XElement("key", "EnvironmentVariables"), environment);
        var xml = new XDocument(new XDeclaration("1.0", "UTF-8", "yes"),
            new XDocumentType("plist", "-//Apple//DTD PLIST 1.0//EN", "http://www.apple.com/DTDs/PropertyList-1.0.dtd", null),
            new XElement("plist", new XAttribute("version", "1.0"), dict));
        return xml.Declaration + "\n" + xml.DocumentType + "\n" + xml.Root;
    }

    [DllImport("libc", EntryPoint = "getuid")] private static extern uint GetUid();
}
