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
        if (config.Settings.LowDiskThresholdGigabytes < 0) errors.Add("Low disk threshold must not be negative.");
        if (config.Settings.MetricsIntervalSeconds < 1) errors.Add("Metrics interval must be positive.");
        if (config.Settings.LogBufferLines < 1) errors.Add("Log buffer must be positive.");
        if (config.Settings.HistoryRetentionDays < 0) errors.Add("History retention must not be negative.");
        if (config.Settings.MinuteMultipliers is null) errors.Add("Minute multipliers are required.");
        else if (new[] { config.Settings.MinuteMultipliers.Linux, config.Settings.MinuteMultipliers.Windows, config.Settings.MinuteMultipliers.MacOS }.Any(value => value < 0))
            errors.Add("Minute multipliers must not be negative.");
        if (config.Settings.RunnersDirectory is not null && (string.IsNullOrWhiteSpace(config.Settings.RunnersDirectory) || !Path.IsPathFullyQualified(config.Settings.RunnersDirectory) || HasWhitespace(config.Settings.RunnersDirectory)))
            errors.Add("Runners directory must be an absolute path without whitespace.");
        HashSet<string> ids = new(StringComparer.Ordinal);
        HashSet<string> directories = new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (RunnerProfile runner in config.Runners)
        {
            if (runner is null) { errors.Add("Runner cannot be null."); continue; }
            if (string.IsNullOrWhiteSpace(runner.Id) || !Regex.IsMatch(runner.Id, @"^[a-z0-9]+(?:-[a-z0-9]+)*$")) errors.Add("Runner id must be a lowercase slug.");
            if (runner.Id is not null && !ids.Add(runner.Id)) errors.Add($"Duplicate runner id: {runner.Id}.");
            if (string.IsNullOrWhiteSpace(runner.Name)) errors.Add("Runner name is required.");
            if (!Enum.IsDefined(runner.Scope)) errors.Add("Unknown runner scope.");
            if (string.IsNullOrWhiteSpace(runner.Target) || (runner.Scope == RunnerScope.Repository ? !Regex.IsMatch(runner.Target, @"^[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+$") : !Regex.IsMatch(runner.Target, @"^[A-Za-z0-9_.-]+$")))
                errors.Add("Runner target must be owner/repo or an organization name.");
            if (string.IsNullOrWhiteSpace(runner.InstallDirectory) || !Path.IsPathFullyQualified(runner.InstallDirectory) || HasWhitespace(runner.InstallDirectory))
                errors.Add("Runner installation directory must be absolute and contain no whitespace.");
            else if (!directories.Add(Path.TrimEndingDirectorySeparator(runner.InstallDirectory))) errors.Add("Runner installation directories must be unique.");
            if (string.IsNullOrWhiteSpace(runner.WorkDirectory)) errors.Add("Work directory is required.");
            if (!Uri.TryCreate(runner.GitHubUrl, UriKind.Absolute, out Uri? uri) || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp) || !string.IsNullOrEmpty(uri.UserInfo))
                errors.Add("GitHub URL must be an HTTP(S) URL without credentials.");
            if (runner.Labels is null || runner.Labels.Any(label => string.IsNullOrWhiteSpace(label) || label.Any(char.IsControl))) errors.Add("Labels must be nonempty and contain no control characters.");
        }
        return errors;
    }

    private static bool HasWhitespace(string value) => value.Any(char.IsWhiteSpace);
}
