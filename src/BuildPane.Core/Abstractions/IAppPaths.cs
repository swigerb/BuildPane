namespace BuildPane.Core.Abstractions;

/// <summary>
/// Every location BuildPane uses. The <c>BUILDPANE_HOME</c> environment variable, or an explicit root, moves all of
/// them below one directory. Reading a property never creates anything; <see cref="EnsureCreated"/> does.
/// </summary>
public interface IAppPaths
{
    /// <summary>Identifies this set of paths; two processes sharing it share the daemon and its lock.</summary>
    string DataDirectory { get; }

    string ConfigFile { get; }
    string DatabaseFile { get; }
    string DownloadsDirectory { get; }
    string LogsDirectory { get; }

    /// <summary>Locks and per-runner bookkeeping.</summary>
    string StateDirectory { get; }

    /// <summary>Default parent of runner installations. Avoids whitespace where the platform default has it.</summary>
    string RunnersDirectory { get; }

    /// <summary>Generated hook scripts. Avoids whitespace for the same reason.</summary>
    string HooksDirectory { get; }

    /// <summary>Queue of hook event files, with one subdirectory per runner id.</summary>
    string EventsDirectory { get; }

    /// <summary>Holds the Unix socket. Short, because socket paths are limited to about 100 bytes.</summary>
    string RuntimeDirectory { get; }

    /// <summary>Creates the directories; on Unix they are readable by the current user only.</summary>
    void EnsureCreated();
}
