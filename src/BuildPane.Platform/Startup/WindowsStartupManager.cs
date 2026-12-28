using System.Runtime.InteropServices;
using System.Text;
using System.Xml.Linq;
using BuildPane.Core.Abstractions;
using BuildPane.Core.Models;

namespace BuildPane.Platform.Startup;

public sealed class WindowsStartupManager : IStartupManager
{
    internal const string TaskName = "BuildPane";
    private const string RegistryKey = @"HKCU\Software\Microsoft\Windows\CurrentVersion\Run";
    private readonly IProcessRunner processes;
    private readonly IAppPaths paths;
    private readonly LaunchCommand launch;
    private readonly string taskName;

    public IReadOnlyList<StartupMode> SupportedModes => [StartupMode.Background, StartupMode.Interactive];

    public WindowsStartupManager(IProcessRunner processes, IAppPaths paths, LaunchCommand launch) : this(processes, paths, launch, TaskName) { }

    internal WindowsStartupManager(IProcessRunner processes, IAppPaths paths, LaunchCommand launch, string taskName)
    {
        this.processes = processes;
        this.paths = paths;
        this.launch = launch;
        this.taskName = taskName;
    }

    public async Task EnableAsync(StartupMode mode, CancellationToken cancellationToken = default)
    {
        paths.EnsureCreated();
        string file = Path.Combine(paths.StateDirectory, $"startup-{Guid.NewGuid():N}.xml");
        try
        {
            await File.WriteAllTextAsync(file, BuildXml(mode, launch, WindowsTerminal(), sessionFile: SessionFile), new UnicodeEncoding(false, true), cancellationToken);
            var result = await StartupHelpers.RunAsync(processes, "schtasks.exe", ["/Create", "/TN", taskName, "/XML", file, "/F"],
                cancellationToken, optional: true);
            if (result.ExitCode != 0)
            {
                if (!IsDenied(result)) throw new BuildPaneException($"schtasks.exe failed: {StartupHelpers.Clean(result.StandardError, result.StandardOutput)}");
                var existing = await QueryAsync(cancellationToken);
                if (existing.ExitCode == 0) throw new BuildPaneException("The existing BuildPane task cannot be replaced: " +
                    StartupHelpers.Clean(result.StandardError, result.StandardOutput));
                string script = RegistryScriptPath;
                await File.WriteAllTextAsync(script, BuildScript(mode, launch, WindowsTerminal()), new UTF8Encoding(true), cancellationToken);
                string command = BuildRegistryCommand(script);
                if (command.Length > 260) throw new BuildPaneException("The startup script path is too long for the Windows Run registry value.");
                await StartupHelpers.RunAsync(processes, "reg.exe", ["ADD", RegistryKey, "/v", taskName, "/t", "REG_SZ", "/d",
                    command, "/f"], cancellationToken);
            }
            else
            {
                var registry = await RegistryQueryAsync(cancellationToken);
                if (registry.ExitCode == 0)
                    await StartupHelpers.RunAsync(processes, "reg.exe", ["DELETE", RegistryKey, "/v", taskName, "/f"], cancellationToken);
                if (File.Exists(RegistryScriptPath)) File.Delete(RegistryScriptPath);
            }
        }
        finally { if (File.Exists(file)) File.Delete(file); }
    }

    public async Task DisableAsync(CancellationToken cancellationToken = default)
    {
        var status = await QueryAsync(cancellationToken);
        if (status.ExitCode == 0)
            await StartupHelpers.RunAsync(processes, "schtasks.exe", ["/Delete", "/TN", taskName, "/F"], cancellationToken);
        var registry = await RegistryQueryAsync(cancellationToken);
        if (registry.ExitCode == 0)
            await StartupHelpers.RunAsync(processes, "reg.exe", ["DELETE", RegistryKey, "/v", taskName, "/f"], cancellationToken);
        if (File.Exists(RegistryScriptPath)) File.Delete(RegistryScriptPath);
    }

    public async Task<StartupStatus> GetStatusAsync(CancellationToken cancellationToken = default)
    {
        var status = await QueryAsync(cancellationToken);
        if (status.ExitCode != 0)
        {
            var registry = await RegistryQueryAsync(cancellationToken);
            if (registry.ExitCode != 0) return new StartupStatus(false, null, true);
            string value = registry.StandardOutput;
            int index = value.IndexOf("REG_SZ", StringComparison.OrdinalIgnoreCase);
            if (index < 0) return new StartupStatus(true, null, false, "The startup registry value could not be read.");
            string command = value[(index + "REG_SZ".Length)..].Trim();
            string[] parts = command.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0) return new StartupStatus(true, null, false, "The startup registry value is empty.");
            try
            {
                string script;
                if (command.Contains(" -File ", StringComparison.OrdinalIgnoreCase))
                {
                    string scriptFile = RegistryScriptPath;
                    if (!File.Exists(scriptFile)) return new StartupStatus(true, null, false, "The startup script could not be found.");
                    script = File.ReadAllText(scriptFile);
                }
                else
                {
                    script = Encoding.Unicode.GetString(Convert.FromBase64String(parts[^1]));
                }
                StartupMode? mode = script.Contains("# BuildPane startup:interactive", StringComparison.Ordinal) ? StartupMode.Interactive :
                    script.Contains("# BuildPane startup:background", StringComparison.Ordinal) ? StartupMode.Background : null;
                string? file = script.Split('\n').FirstOrDefault(x => x.StartsWith("# BuildPane launch:", StringComparison.Ordinal))?["# BuildPane launch:".Length..].Trim();
                bool healthy = mode is not null && !string.IsNullOrWhiteSpace(file) && !PolicyBlocksScripts() &&
                    (!Path.IsPathRooted(file) || File.Exists(file)) && (!OperatingSystem.IsWindows() || File.Exists(PowerShell()));
                return new StartupStatus(true, mode, healthy, healthy ? "Registered in the current user's startup registry." : "The startup executable or PowerShell execution policy is unavailable.");
            }
            catch (FormatException) { return new StartupStatus(true, null, false, "The startup registry value could not be decoded."); }
        }
        try
        {
            var document = XDocument.Parse(status.StandardOutput);
            var root = document.Root ?? throw new FormatException();
            XNamespace ns = root.Name.Namespace;
            string description = StartupHelpers.Element(root.Element(ns + "RegistrationInfo")?.Element(ns + "Description"));
            StartupMode? mode = description.EndsWith(":interactive", StringComparison.Ordinal) ? StartupMode.Interactive :
                description.EndsWith(":background", StringComparison.Ordinal) ? StartupMode.Background : null;
            var command = root.Descendants(ns + "Command").FirstOrDefault()?.Value;
            var arguments = root.Descendants(ns + "Arguments").FirstOrDefault()?.Value;
            string launchFile = DecodeLaunch(StartupHelpers.Element(root.Element(ns + "RegistrationInfo")?.Element(ns + "Documentation")));
            bool executable = string.IsNullOrWhiteSpace(launchFile) || !Path.IsPathRooted(launchFile) || File.Exists(launchFile);
            if (root.Element(ns + "Settings")?.Element(ns + "Enabled")?.Value == "false")
                return new StartupStatus(false, null, true);
            var trigger = root.Element(ns + "Triggers")?.Element(ns + "LogonTrigger");
            var principal = root.Element(ns + "Principals")?.Element(ns + "Principal");
            bool healthy = mode is not null && !string.IsNullOrWhiteSpace(command) && (!OperatingSystem.IsWindows() || File.Exists(command)) && executable &&
                !string.IsNullOrWhiteSpace(arguments) && trigger is not null && trigger.Element(ns + "Enabled")?.Value != "false" &&
                (!OperatingSystem.IsWindows() || principal?.Element(ns + "UserId")?.Value == System.Security.Principal.WindowsIdentity.GetCurrent().User?.Value);
            return new StartupStatus(true, mode, healthy, healthy ? null : "The task is missing its executable or logon trigger.");
        }
        catch (Exception e) when (e is System.Xml.XmlException or FormatException)
        {
            return new StartupStatus(true, null, false, "The startup task definition could not be read.");
        }
    }

    private Task<ProcessResult> QueryAsync(CancellationToken cancellationToken) =>
        StartupHelpers.RunAsync(processes, "schtasks.exe", ["/Query", "/TN", taskName, "/XML"], cancellationToken, optional: true);

    private Task<ProcessResult> RegistryQueryAsync(CancellationToken cancellationToken) =>
        StartupHelpers.RunAsync(processes, "reg.exe", ["QUERY", RegistryKey, "/v", taskName], cancellationToken, optional: true);

    /// <summary>Names the Windows session in which the startup task has started BuildPane.</summary>
    private string SessionFile => Path.Combine(paths.StateDirectory, "startup.session");

    private string RegistryScriptPath => Path.Combine(paths.StateDirectory, "startup.ps1");

    internal static bool IsDenied(ProcessResult result, string? localizedAccessDenied = null)
    {
        if (result.ExitCode is 5 or 1314 or unchecked((int)0x80070005) or unchecked((int)0x80070522)) return true;
        if (OperatingSystem.IsWindows()) localizedAccessDenied ??= WindowsErrorMessage(5);
        string? localizedPrivilegeNotHeld = OperatingSystem.IsWindows() ? WindowsErrorMessage(1314) : null;
        string[] messages = [result.StandardError, result.StandardOutput];
        foreach (string message in messages)
        {
            if (message.Contains("0x80070005", StringComparison.OrdinalIgnoreCase) ||
                message.Contains("0x80070522", StringComparison.OrdinalIgnoreCase) ||
                message.Contains("access is denied", StringComparison.OrdinalIgnoreCase) ||
                message.Contains("access denied", StringComparison.OrdinalIgnoreCase)) return true;
            if (!string.IsNullOrWhiteSpace(localizedAccessDenied) &&
                message.Contains(localizedAccessDenied.TrimEnd('.'), StringComparison.OrdinalIgnoreCase)) return true;
            if (!string.IsNullOrWhiteSpace(localizedPrivilegeNotHeld) &&
                message.Contains(localizedPrivilegeNotHeld.TrimEnd('.'), StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    private static string WindowsErrorMessage(int code)
    {
        var text = new char[512];
        uint count = FormatMessage(0x00001000 | 0x00000200, IntPtr.Zero, (uint)code, 0, text, (uint)text.Length, IntPtr.Zero);
        return count > 0 ? new string(text, 0, (int)count).Trim() : "";
    }

    [DllImport("kernel32.dll", EntryPoint = "FormatMessageW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint FormatMessage(uint flags, IntPtr source, uint message, uint language, [Out] char[] buffer, uint size, IntPtr arguments);

    internal static string? WindowsTerminal()
    {
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string alias = Path.Combine(local, "Microsoft", "WindowsApps", "wt.exe");
        if (File.Exists(alias)) return alias;
        return null;
    }

    internal static string BuildXml(StartupMode mode, LaunchCommand launch, string? terminal = null, string? userSid = null, string? sessionFile = null)
    {
        string encoded = Encode(mode, launch, terminal, sessionFile);
        string? sid = userSid ?? (OperatingSystem.IsWindows() ? System.Security.Principal.WindowsIdentity.GetCurrent().User?.Value
            ?? throw new BuildPaneException("Could not determine the current Windows user SID.") : null);
        XNamespace ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";
        var principal = new XElement(ns + "Principal", new XAttribute("id", "Author"));
        if (sid is not null) principal.Add(new XElement(ns + "UserId", sid));
        principal.Add(new XElement(ns + "LogonType", "InteractiveToken"), new XElement(ns + "RunLevel", "LeastPrivilege"));
        var trigger = new XElement(ns + "LogonTrigger", new XElement(ns + "Enabled", "true"));
        // Something can cut the task off while the user signs in, before it has started BuildPane. Windows doesn't count that as
        // a failure to restart after, so the task repeats, and does nothing once it has succeeded in the same session.
        if (sessionFile is not null)
            trigger.Add(new XElement(ns + "Repetition", new XElement(ns + "Interval", "PT1M"), new XElement(ns + "Duration", "PT5M"), new XElement(ns + "StopAtDurationEnd", "false")));
        if (sid is not null) trigger.Add(new XElement(ns + "UserId", sid));
        var xml = new XDocument(new XDeclaration("1.0", "utf-16", "yes"), new XElement(ns + "Task", new XAttribute("version", "1.2"),
            new XElement(ns + "RegistrationInfo", new XElement(ns + "Description", "BuildPane startup:" + mode.ToString().ToLowerInvariant()),
                new XElement(ns + "Documentation", "base64:" + Convert.ToBase64String(Encoding.UTF8.GetBytes(launch.FileName)))),
            new XElement(ns + "Triggers", trigger),
            new XElement(ns + "Principals", principal),
            new XElement(ns + "Settings", new XElement(ns + "MultipleInstancesPolicy", "IgnoreNew"), new XElement(ns + "DisallowStartIfOnBatteries", "false"),
                new XElement(ns + "StopIfGoingOnBatteries", "false"), new XElement(ns + "AllowHardTerminate", "true"),
                new XElement(ns + "StartWhenAvailable", "true"), new XElement(ns + "Enabled", "true"),
                new XElement(ns + "Hidden", mode == StartupMode.Background ? "true" : "false"), new XElement(ns + "ExecutionTimeLimit", "PT0S")),
            new XElement(ns + "Actions", new XAttribute("Context", "Author"), new XElement(ns + "Exec",
                // Without this host, each repetition would briefly show a window.
                new XElement(ns + "Command", ConsoleHost()), new XElement(ns + "Arguments", "--headless " + StartupHelpers.QuoteWindows(PowerShell()) + " -NoLogo -NoProfile -NonInteractive -WindowStyle Hidden -EncodedCommand " + encoded)))));
        return xml.Declaration + "\n" + xml.ToString();
    }

    internal static string BuildRegistryCommand(string script) =>
        StartupHelpers.QuoteWindows(PowerShell()) + " -NoLogo -NoProfile -NonInteractive -WindowStyle Hidden -ExecutionPolicy Bypass -File " + StartupHelpers.QuoteWindows(script);

    private static string DecodeLaunch(string value)
    {
        if (!value.StartsWith("base64:", StringComparison.Ordinal)) return value;
        return Encoding.UTF8.GetString(Convert.FromBase64String(value["base64:".Length..]));
    }

    private static bool PolicyBlocksScripts()
    {
        if (!OperatingSystem.IsWindows()) return false;
        foreach (var hive in new[] { Microsoft.Win32.Registry.LocalMachine, Microsoft.Win32.Registry.CurrentUser })
        {
            using var key = hive.OpenSubKey(@"SOFTWARE\Policies\Microsoft\Windows\PowerShell");
            if (key?.GetValue("EnableScripts") is int enabled && enabled == 0) return true;
            if (key?.GetValue("ExecutionPolicy") is string policy)
                return policy.Equals("Restricted", StringComparison.OrdinalIgnoreCase) || policy.Equals("AllSigned", StringComparison.OrdinalIgnoreCase);
        }
        return false;
    }

    private static string PowerShell() => Path.Combine(Environment.GetEnvironmentVariable("SystemRoot") ?? @"C:\Windows",
        "System32", "WindowsPowerShell", "v1.0", "powershell.exe");

    private static string ConsoleHost() => Path.Combine(Environment.GetEnvironmentVariable("SystemRoot") ?? @"C:\Windows", "System32", "conhost.exe");

    private static string Encode(StartupMode mode, LaunchCommand launch, string? terminal, string? sessionFile) =>
        Convert.ToBase64String(Encoding.Unicode.GetBytes(BuildScript(mode, launch, terminal, sessionFile)));

    private static string BuildScript(StartupMode mode, LaunchCommand launch, string? terminal, string? sessionFile = null)
    {
        string host = ConsoleHost();
        List<string> command = mode == StartupMode.Background
            ? [host, "--headless", .. StartupHelpers.Command(launch, "daemon")]
            : terminal is not null ? [terminal, "-w", "new", .. StartupHelpers.Command(launch, "start", "--watch")]
            : [host, .. StartupHelpers.Command(launch, "start", "--watch")];
        var script = new StringBuilder();
        script.Append("# BuildPane startup:").Append(mode.ToString().ToLowerInvariant()).Append('\n');
        script.Append("# BuildPane launch:").Append(launch.FileName.Replace("\r", "", StringComparison.Ordinal).Replace("\n", "", StringComparison.Ordinal)).Append('\n');
        script.Append("$ErrorActionPreference='Stop';");
        string file = StartupHelpers.QuotePowerShell(sessionFile ?? "");
        // A daemon that the user has stopped stays stopped. Windows can use the ID of a session again after a restart, so a mark
        // counts only for a little longer than the task repeats.
        if (sessionFile is not null)
            script.Append("$session = & \"$env:SystemRoot\\System32\\whoami.exe\" /logonid; if ($session -and (Test-Path -LiteralPath ").Append(file)
                .Append(") -and (Get-Content -LiteralPath ").Append(file).Append(" -TotalCount 1) -eq $session -and (Get-Item -LiteralPath ").Append(file)
                .Append(").LastWriteTimeUtc -gt [DateTime]::UtcNow.AddMinutes(-10)) { exit 0 }; $global:LASTEXITCODE = $null;");
        foreach (var (key, value) in StartupHelpers.EnvironmentValues())
            script.Append("$env:").Append(key).Append(" = ").Append(StartupHelpers.QuotePowerShell(value)).Append(';');
        script.Append("& ").AppendJoin(" ", command.Select(StartupHelpers.QuotePowerShell));
        if (sessionFile is not null) script.Append("; Set-Content -LiteralPath ").Append(file).Append(" -Value $session -Encoding ASCII");
        script.Append("; if ($LASTEXITCODE -ne $null) { exit $LASTEXITCODE }");
        return script.ToString();
    }
}
