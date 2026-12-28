using BuildPane.Core.Models;
using Spectre.Console;
using Spectre.Console.Rendering;

namespace BuildPane.Cli.Dashboard;

/// <summary>
/// The colors of a theme. Everything is drawn in the colors of the dark theme, which stand for what they mean, and a
/// palette replaces them in the finished output. That way no pane has to know the theme.
/// </summary>
public sealed record Palette(Color Text, Color Muted, Color Accent, Color Good, Color Caution, Color Bad)
{
    // Colors above 15 look the same in every terminal; the first 16 follow the terminal's own scheme.
    internal static Palette Dark { get; } = new(Color.White, Color.Grey, Color.Cyan1, Color.Lime, Color.Yellow, Color.Red);
    internal static Palette Light { get; } = Of(text: 234, muted: 241, accent: 24, good: 22, caution: 94, bad: 124);
    internal static Palette HighContrastDark { get; } = Of(text: 231, muted: 252, accent: 51, good: 120, caution: 226, bad: 217);
    internal static Palette HighContrastLight { get; } = Of(text: 16, muted: 237, accent: 18, good: 22, caution: 52, bad: 88);
    internal static Palette ColorblindDark { get; } = Of(text: 231, muted: 247, accent: 159, good: 75, caution: 228, bad: 208);
    internal static Palette ColorblindLight { get; } = Of(text: 234, muted: 241, accent: 54, good: 25, caution: 58, bad: 130);

    internal static bool NeedsBackground(ColorTheme theme) => theme is not (ColorTheme.Dark or ColorTheme.Light);

    /// <param name="lightBackground">Null when the terminal did not say.</param>
    internal static Palette For(ColorTheme theme, bool? lightBackground) => (theme, lightBackground ?? false) switch
    {
        (ColorTheme.Light, _) or (ColorTheme.Auto, true) => Light,
        (ColorTheme.HighContrast, var light) => light ? HighContrastLight : HighContrastDark,
        (ColorTheme.Colorblind, var light) => light ? ColorblindLight : ColorblindDark,
        _ => Dark,
    };

    internal IRenderable Apply(IRenderable content) => this == Dark ? content : new Recolored(content, this);

    private Color Replace(Color color) =>
        color == Dark.Text ? Text : color == Dark.Muted ? Muted : color == Dark.Accent ? Accent
        : color == Dark.Good ? Good : color == Dark.Caution ? Caution : color == Dark.Bad ? Bad : color;

    private static Palette Of(int text, int muted, int accent, int good, int caution, int bad) =>
        new(Color.FromInt32(text), Color.FromInt32(muted), Color.FromInt32(accent), Color.FromInt32(good), Color.FromInt32(caution), Color.FromInt32(bad));

    private sealed class Recolored(IRenderable content, Palette palette) : IRenderable
    {
        public Measurement Measure(RenderOptions options, int maxWidth) => content.Measure(options, maxWidth);

        public IEnumerable<Segment> Render(RenderOptions options, int maxWidth)
        {
            foreach (Segment segment in content.Render(options, maxWidth))
                yield return segment.IsControlCode || segment.IsLineBreak || segment.Style.Foreground == Color.Default ? segment
                    : new Segment(segment.Text, new Style(palette.Replace(segment.Style.Foreground), segment.Style.Background, segment.Style.Decoration), segment.Link);
        }
    }
}
