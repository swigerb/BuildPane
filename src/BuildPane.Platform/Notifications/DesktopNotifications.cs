using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using BuildPane.Core.Abstractions;
using BuildPane.Core.Processes;
using Microsoft.Win32;

namespace BuildPane.Platform.Notifications;

public sealed class DesktopNotifications : IDesktopNotifications
{
    private const string TitleVariable = "BUILDPANE_NOTIFICATION_TITLE";
    private const string DetailVariable = "BUILDPANE_NOTIFICATION_DETAIL";

    // Text arrives in environment variables and becomes text nodes, so nothing in it can act as script or markup.
    // Windows shows toasts only for a registered application id.
    private const string WindowsScript = $$"""
        try {
            $ErrorActionPreference = 'Stop'
            $ProgressPreference = 'SilentlyContinue'
            # Windows keeps showing the bare id if it once saw a notification without its registration, so the id is the plain name.
            $id = 'BuildPane'
            $key = 'HKCU:\Software\Classes\AppUserModelId\' + $id
            # From before version 0.3.
            Remove-Item -LiteralPath 'HKCU:\Software\Classes\AppUserModelId\Swigerb.BuildPane' -Recurse -Force -ErrorAction SilentlyContinue
            if (-not (Test-Path -LiteralPath $key)) { New-Item -Path $key -Force | Out-Null }
            New-ItemProperty -LiteralPath $key -Name DisplayName -Value BuildPane -Force | Out-Null
            $null = [Windows.UI.Notifications.ToastNotificationManager, Windows.UI.Notifications, ContentType = WindowsRuntime]
            $null = [Windows.UI.Notifications.ToastNotification, Windows.UI.Notifications, ContentType = WindowsRuntime]
            $xml = [Windows.UI.Notifications.ToastNotificationManager]::GetTemplateContent([Windows.UI.Notifications.ToastTemplateType]::ToastText02)
            $text = $xml.GetElementsByTagName('text')
            $null = $text.Item(0).AppendChild($xml.CreateTextNode($env:{{TitleVariable}}))
            $null = $text.Item(1).AppendChild($xml.CreateTextNode([string]$env:{{DetailVariable}}))
            $notifier = [Windows.UI.Notifications.ToastNotificationManager]::CreateToastNotifier($id)
            # Empty or an error before the first notification.
            try { $setting = [string]$notifier.Setting } catch { $setting = '' }
            if ($setting -like 'Disabled*') { throw "Windows notifications are turned off ($setting)." }
            $notifier.Show([Windows.UI.Notifications.ToastNotification]::new($xml))
        } catch {
            [Console]::Error.WriteLine($_.Exception.Message)
            exit 1
        }
        """;

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);
    private readonly IProcessRunner processes;
    private readonly OSPlatformKind platform;
    private readonly Func<string, string?> environment;
    private readonly Func<string, bool> fileExists;
    private readonly Func<int> sessionId;
    private readonly Func<bool> turnedOff;

    internal enum OSPlatformKind { Windows, MacOS, Linux }

    public DesktopNotifications(IProcessRunner processes) : this(processes,
        OperatingSystem.IsWindows() ? OSPlatformKind.Windows : OperatingSystem.IsMacOS() ? OSPlatformKind.MacOS : OSPlatformKind.Linux,
        Environment.GetEnvironmentVariable, File.Exists, CurrentSession, WindowsTurnedOff)
    { }

    internal DesktopNotifications(IProcessRunner processes, OSPlatformKind platform, Func<string, string?> environment, Func<string, bool> fileExists, Func<int> sessionId, Func<bool>? turnedOff = null)
    {
        this.processes = processes; this.platform = platform; this.environment = environment; this.fileExists = fileExists; this.sessionId = sessionId; this.turnedOff = turnedOff ?? (() => false);
    }

    public async Task<string?> CheckAsync(CancellationToken cancellationToken = default)
    {
        switch (platform)
        {
            case OSPlatformKind.Windows:
                if (sessionId() == 0) return "BuildPane is not running in a desktop session.";
                if (turnedOff()) return "Windows notifications are turned off. Turn them on in Settings, System, Notifications.";
                return fileExists(PowerShell) ? null : "Windows PowerShell was not found.";
            case OSPlatformKind.MacOS:
                (ProcessResult? result, string? problem) = await RunAsync(new("/bin/launchctl", ["managername"]), cancellationToken);
                return problem ?? (result!.StandardOutput.Trim() == "Aqua" ? null : "BuildPane is not running in a desktop session.");
            default:
                if (ProgramPath.Find("notify-send", false, environment("PATH"), null, fileExists) is null)
                    return "notify-send was not found. Install libnotify (libnotify-bin on Debian and Ubuntu).";
                return !string.IsNullOrEmpty(environment("DBUS_SESSION_BUS_ADDRESS")) || environment("XDG_RUNTIME_DIR") is { Length: > 0 } runtime && fileExists(runtime + "/bus")
                    ? null : "BuildPane is not running in a desktop session.";
        }
    }

    public async Task<string?> SendAsync(string title, string detail, CancellationToken cancellationToken = default)
    {
        ProcessSpec spec = platform switch
        {
            OSPlatformKind.Windows => new(PowerShell, ["-NoLogo", "-NoProfile", "-NonInteractive", "-OutputFormat", "Text", "-EncodedCommand", Convert.ToBase64String(Encoding.Unicode.GetBytes(WindowsScript))])
            {
                // PowerShell 7 puts its own modules on this path, and Windows PowerShell cannot load them. Without it, it uses its own.
                Environment = new Dictionary<string, string?> { [TitleVariable] = title, [DetailVariable] = detail, ["PSModulePath"] = null },
            },
            OSPlatformKind.MacOS => new("/usr/bin/osascript", ["-e", "on run argv", "-e", "display notification (item 2 of argv) with title (item 1 of argv)", "-e", "end run", "--", title, detail]),
            // The detail may contain markup, which many notification services interpret.
            _ => new("notify-send", ["--app-name=BuildPane", "--", title, detail.Replace("&", "&amp;", StringComparison.Ordinal).Replace("<", "&lt;", StringComparison.Ordinal).Replace(">", "&gt;", StringComparison.Ordinal)]),
        };
        (ProcessResult? result, string? problem) = await RunAsync(spec, cancellationToken);
        if (problem is not null || result!.ExitCode == 0) return problem;
        // Windows PowerShell can put serialized objects around the message.
        string? error = result.StandardError.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .FirstOrDefault(line => !line.StartsWith("#<", StringComparison.Ordinal) && !line.StartsWith("<Objs", StringComparison.Ordinal));
        return error ?? $"{Name(spec)} exited with code {result.ExitCode}.";
    }

    private async Task<(ProcessResult? Result, string? Problem)> RunAsync(ProcessSpec spec, CancellationToken cancellationToken)
    {
        try { return (await processes.RunAsync(spec, Timeout, cancellationToken), null); }
        catch (TimeoutException) { return (null, $"{Name(spec)} did not answer in time."); }
        catch (Exception error) when (error is Win32Exception or IOException) { return (null, $"{Name(spec)} could not be started: {error.Message}"); }
    }

    private static string Name(ProcessSpec spec) => spec.FileName[(spec.FileName.LastIndexOfAny(['/', '\\']) + 1)..];

    private string PowerShell => (environment("SystemRoot") ?? @"C:\Windows") + @"\System32\WindowsPowerShell\v1.0\powershell.exe";

    /// <summary>The switch for all apps in the settings of Windows. Without a value, notifications are on.</summary>
    private static bool WindowsTurnedOff()
    {
        if (!OperatingSystem.IsWindows()) return false;
        try { return Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\PushNotifications", "ToastEnabled", null) is 0; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException) { return false; }
    }

    /// <summary>Services run in session 0, which has no desktop.</summary>
    private static int CurrentSession()
    {
        using Process current = Process.GetCurrentProcess();
        return current.SessionId;
    }
}
