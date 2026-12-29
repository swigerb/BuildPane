using BuildPane.Core.Abstractions;
using BuildPane.Core.Models;
using BuildPane.Runner.Processes;

namespace BuildPane.Cli.Commands;

/// <summary>Opens a page in the user's browser without letting the browser write to the dashboard's terminal.</summary>
public sealed class BrowserLauncher(IProcessRunner processes, Func<string, bool>? exists = null)
{
    // wslview opens the Windows browser from WSL.
    private static readonly string[] LinuxOpeners = ["wslview", "xdg-open"];

    public void Open(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) || uri.Scheme != Uri.UriSchemeHttps) throw new BuildPaneException("Only https addresses can be opened.");
        try { processes.StartDetached(Spec(uri.AbsoluteUri)); }
        catch (System.ComponentModel.Win32Exception) { throw NoBrowser(uri.AbsoluteUri); }
    }

    private ProcessSpec Spec(string url)
    {
        if (OperatingSystem.IsWindows()) return new("rundll32.exe", ["url.dll,FileProtocolHandler", url]);
        if (OperatingSystem.IsMacOS()) return new("open", [url]);
        string opener = LinuxOpeners.FirstOrDefault(exists ?? (name => ProgramPath.Find(name) is not null)) ?? throw NoBrowser(url);
        return new("/bin/sh", ["-c", "exec \"$1\" \"$2\" >/dev/null 2>&1", "sh", exists is null ? ProgramPath.Resolve(opener) : opener, url]);
    }

    private static BuildPaneException NoBrowser(string url) => new("No browser found. Open " + url);
}
