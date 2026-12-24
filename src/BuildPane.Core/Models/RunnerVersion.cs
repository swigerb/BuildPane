namespace BuildPane.Core.Models;

public static class RunnerVersion
{
    /// <summary>
    /// Whether <paramref name="running"/> is older than <paramref name="latest"/>. Null when either is missing or is not
    /// a plain dotted version, which must not be shown as an available update.
    /// </summary>
    public static bool? IsOutdated(string? running, string? latest) =>
        Parse(running) is { } current && Parse(latest) is { } newest ? current < newest : null;

    private static Version? Parse(string? text)
    {
        if (text is null) return null;
        text = text.Trim();
        if (text.StartsWith('v')) text = text[1..];
        if (!Version.TryParse(text, out Version? version)) return null;

        // Missing parts are -1, which would make 2.330 older than 2.330.0.
        return new(version.Major, version.Minor, Math.Max(0, version.Build), Math.Max(0, version.Revision));
    }
}
