using System.Text.Json.Serialization;

namespace BuildPane.Core.Models;

/// <summary>Colors of the dashboard and of charts.</summary>
public enum ColorTheme
{
    /// <summary><see cref="Light"/> when the terminal says that its background is light, else <see cref="Dark"/>.</summary>
    [JsonStringEnumMemberName("auto")] Auto,
    [JsonStringEnumMemberName("dark")] Dark,
    [JsonStringEnumMemberName("light")] Light,
    /// <summary>For the background that the terminal reports, like <see cref="Colorblind"/>.</summary>
    [JsonStringEnumMemberName("high-contrast")] HighContrast,
    /// <summary>Tells success and failure apart by blue and orange instead of green and red.</summary>
    [JsonStringEnumMemberName("colorblind")] Colorblind,
}
