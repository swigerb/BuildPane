using BuildPane.Core.Abstractions;

namespace BuildPane.Core.Configuration;

public sealed class AppPaths : IAppPaths
{
    public AppPaths(string? home = null)
    {
        home ??= Environment.GetEnvironmentVariable("BUILDPANE_HOME");
        if (!string.IsNullOrWhiteSpace(home))
        {
            string root = Path.GetFullPath(home);
            DataDirectory = root;
            ConfigFile = Path.Combine(root, "config.json");
            RunnersDirectory = Path.Combine(root, "runners");
            HooksDirectory = Path.Combine(root, "hooks");
            RuntimeDirectory = Path.Combine(root, "run");
        }
        else
        {
            string user = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (OperatingSystem.IsWindows())
            {
                DataDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BuildPane");
                ConfigFile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "BuildPane", "config.json");
                RunnersDirectory = Path.Combine(DataDirectory, "runners");
                HooksDirectory = Path.Combine(DataDirectory, "hooks");
                RuntimeDirectory = Path.Combine(DataDirectory, "run");
            }
            else if (OperatingSystem.IsMacOS())
            {
                DataDirectory = Path.Combine(user, "Library", "Application Support", "BuildPane");
                ConfigFile = Path.Combine(DataDirectory, "config.json");
                RunnersDirectory = Path.Combine(user, ".buildpane", "runners");
                HooksDirectory = Path.Combine(user, ".buildpane", "hooks");
                RuntimeDirectory = Path.Combine(user, ".buildpane", "run");
            }
            else
            {
                DataDirectory = Path.Combine(Xdg("XDG_DATA_HOME", Path.Combine(user, ".local", "share")), "buildpane");
                ConfigFile = Path.Combine(Xdg("XDG_CONFIG_HOME", Path.Combine(user, ".config")), "buildpane", "config.json");
                RunnersDirectory = Path.Combine(DataDirectory, "runners");
                HooksDirectory = Path.Combine(DataDirectory, "hooks");
                RuntimeDirectory = ResolveLinuxRuntimeDirectory(DataDirectory, Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR"));
            }
        }

        DatabaseFile = Path.Combine(DataDirectory, "history.db");
        DownloadsDirectory = Path.Combine(DataDirectory, "downloads");
        LogsDirectory = Path.Combine(DataDirectory, "logs");
        StateDirectory = Path.Combine(DataDirectory, "state");
        EventsDirectory = Path.Combine(DataDirectory, "events");
    }

    public string DataDirectory { get; }
    public string ConfigFile { get; }
    public string DatabaseFile { get; }
    public string DownloadsDirectory { get; }
    public string LogsDirectory { get; }
    public string StateDirectory { get; }
    public string RunnersDirectory { get; }
    public string HooksDirectory { get; }
    public string EventsDirectory { get; }
    public string RuntimeDirectory { get; }

    public void EnsureCreated()
    {
        foreach (string path in new[] { DataDirectory, Path.GetDirectoryName(ConfigFile)!, DownloadsDirectory, LogsDirectory,
                     StateDirectory, RunnersDirectory, HooksDirectory, EventsDirectory, RuntimeDirectory })
        {
            if (OperatingSystem.IsWindows())
                Directory.CreateDirectory(path);
            else
            {
                Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
        }
    }

    internal static string ResolveLinuxRuntimeDirectory(string dataDirectory, string? runtimeDirectory)
    {
        return !string.IsNullOrWhiteSpace(runtimeDirectory) && Path.IsPathFullyQualified(runtimeDirectory)
            ? Path.Combine(runtimeDirectory, "buildpane") : Path.Combine(dataDirectory, "run");
    }

    private static string Xdg(string name, string fallback)
    {
        string? value = Environment.GetEnvironmentVariable(name);
        return !string.IsNullOrWhiteSpace(value) && Path.IsPathFullyQualified(value) ? value : fallback;
    }
}
