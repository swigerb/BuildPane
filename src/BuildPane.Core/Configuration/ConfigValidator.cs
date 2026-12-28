using System.Text.RegularExpressions;
using BuildPane.Core.Models;

namespace BuildPane.Core.Configuration;

public static class ConfigValidator
{
    public static IReadOnlyList<string> Validate(BuildPaneConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        List<string> errors = [];
        if (config.SchemaVersion != BuildPaneConfig.CurrentSchemaVersion) errors.Add("Unsupported schema version.");
        if (config.Settings is null) return ["Settings are required."];
        if (config.Runners is null) return ["Runners are required."];
        if (config.Hooks is null) errors.Add("Hooks are required.");
        if (config.Notifications is null) errors.Add("Notifications must be an object.");
        if (config.Mcp is null) errors.Add("Mcp must be an object.");
        if (config.Settings.LowDiskThresholdGigabytes < 0) errors.Add("Low disk threshold must not be negative.");
        if (config.Settings.MetricsIntervalSeconds < 1) errors.Add("Metrics interval must be positive.");
        if (config.Settings.LogBufferLines < 1) errors.Add("Log buffer must be positive.");
        if (config.Settings.HistoryRetentionDays < 0) errors.Add("History retention must not be negative.");
        if (config.Settings.MinuteMultipliers is null) errors.Add("Minute multipliers are required.");
        else if (new[] { config.Settings.MinuteMultipliers.Linux, config.Settings.MinuteMultipliers.Windows, config.Settings.MinuteMultipliers.MacOS }.Any(value => value < 0))
            errors.Add("Minute multipliers must not be negative.");
        if (config.Settings.MinutePrices is not { } prices) errors.Add("Minute prices must be an object.");
        else if (new[] { prices.Linux, prices.LinuxArm, prices.Windows, prices.WindowsArm, prices.MacOS }.Any(value => value is < 0 or > 1000))
            errors.Add("Minute prices must be 0 to 1000 dollars.");
        if (config.Settings.Alerts is null) errors.Add("Alerts must be an object.");
        else if (!(config.Settings.Alerts.SlowMultiplier is 0 or >= 1 and <= 1000) || config.Settings.Alerts.StuckMinutes is < 0 or > 10080 || config.Settings.Alerts.WaitingMinutes is < 0 or > 10080)
            errors.Add("Alerts need a slow multiplier of 0 or 1 to 1000, and 0 to 10080 minutes.");
        if (!Enum.IsDefined(config.Settings.Theme)) errors.Add("Theme must be auto, dark, light, high-contrast or colorblind.");
        if (config.Settings.Repositories is null) errors.Add("Repositories must be a list.");
        else foreach (string repository in config.Settings.Repositories.Where(repository => !GitHubRepository.TryParse(repository, out _)))
            errors.Add($"Repository '{repository}' must be owner/repo or host/owner/repo.");
        if (config.Settings.RunnersDirectory is not null && (string.IsNullOrWhiteSpace(config.Settings.RunnersDirectory) || !Path.IsPathFullyQualified(config.Settings.RunnersDirectory) || HasWhitespace(config.Settings.RunnersDirectory)))
            errors.Add("Runners directory must be an absolute path without whitespace.");
        HashSet<string> ids = new(StringComparer.Ordinal);
        HashSet<string> directories = new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (RunnerProfile runner in config.Runners)
        {
            if (runner is null) { errors.Add("Runner cannot be null."); continue; }
            if (string.IsNullOrWhiteSpace(runner.Id) || !Regex.IsMatch(runner.Id, @"\A[a-z0-9]+(?:-[a-z0-9]+)*\z")) errors.Add("Runner id must be a lowercase slug.");
            if (runner.Id is not null && !ids.Add(runner.Id)) errors.Add($"Duplicate runner id: {runner.Id}.");
            if (string.IsNullOrWhiteSpace(runner.Name)) errors.Add("Runner name is required.");
            else if (runner.Name.Any(char.IsControl)) errors.Add("Runner name must not contain control characters.");
            if (!Enum.IsDefined(runner.Scope)) errors.Add("Unknown runner scope.");
            if (string.IsNullOrWhiteSpace(runner.Target) || runner.Target.Split('/').Any(segment => segment is "." or "..") ||
                (runner.Scope == RunnerScope.Repository ? !Regex.IsMatch(runner.Target, @"\A[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+\z") : !Regex.IsMatch(runner.Target, @"\A[A-Za-z0-9_.-]+\z")))
                errors.Add("Runner target must be owner/repo or an organization name.");
            if (string.IsNullOrWhiteSpace(runner.InstallDirectory) || !Path.IsPathFullyQualified(runner.InstallDirectory) || HasWhitespace(runner.InstallDirectory))
                errors.Add("Runner installation directory must be absolute and contain no whitespace.");
            else if (!directories.Add(Path.TrimEndingDirectorySeparator(runner.InstallDirectory))) errors.Add("Runner installation directories must be unique.");
            if (string.IsNullOrWhiteSpace(runner.WorkDirectory)) errors.Add("Work directory is required.");
            else if (HasWhitespace(runner.WorkDirectory) || runner.WorkDirectory.Any(char.IsControl)) errors.Add("Work directory must not contain whitespace or control characters.");
            if (!Uri.TryCreate(runner.GitHubUrl, UriKind.Absolute, out Uri? uri) || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp) || !string.IsNullOrEmpty(uri.UserInfo))
                errors.Add("GitHub URL must be an HTTP(S) URL without credentials.");
            if (runner.Labels is null || runner.Labels.Any(label => string.IsNullOrWhiteSpace(label) || label.Any(char.IsControl) || label.Contains(','))) errors.Add("Labels must be nonempty and contain no commas or control characters.");
        }
        return errors;
    }

    private static bool HasWhitespace(string value) => value.Any(char.IsWhiteSpace);
}
