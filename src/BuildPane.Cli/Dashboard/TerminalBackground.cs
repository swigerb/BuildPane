using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using BuildPane.Cli.Commands;
using BuildPane.Cli.Composition;
using BuildPane.Core.Models;
using Spectre.Console;

namespace BuildPane.Cli.Dashboard;

/// <summary>
/// Asks the terminal for its background color. The answer arrives as key presses, so this also reads the keys afterwards:
/// a late answer must not act as hotkeys.
/// </summary>
internal sealed partial class TerminalBackground(IKeyReader keys, TextWriter terminal, TimeProvider time) : IKeyReader
{
    // The second question, for the terminal's features, is answered by all terminals, so its answer ends the wait.
    internal const string Question = "\e]11;?\e\\\e[c";
    internal static readonly TimeSpan Limit = TimeSpan.FromMilliseconds(500);

    /// <summary>How long an answer can still arrive.</summary>
    private static readonly TimeSpan Expected = TimeSpan.FromSeconds(10);

    /// <summary>How long the next piece of an answer can take on a slow connection.</summary>
    internal static readonly TimeSpan Gap = TimeSpan.FromSeconds(3);

    /// <summary>The same for the rest of what may be just the Escape key, which should not feel slow.</summary>
    internal static readonly TimeSpan EscapeGap = TimeSpan.FromMilliseconds(300);

    private readonly Queue<ConsoleKeyInfo> typed = [];
    // Keys that are the beginning of an answer, or are only typed: Escape, a bracket.
    private readonly List<ConsoleKeyInfo> held = [];
    private readonly StringBuilder answer = new();
    private bool answerExpected;
    private bool colorAnswered;
    private bool featuresAnswered;
    private bool inAnswer;
    private bool inFeatures;
    private long asked;
    private long lastPiece;

    /// <summary>The palette for the dashboard, and the reader to use for keys from then on.</summary>
    internal static async Task<(Palette Palette, IKeyReader Keys)> PaletteAsync(CommandOutput output, IKeyReader keys, ColorTheme theme, CancellationToken cancellationToken)
    {
        // The Linux console prints questions that it does not know.
        if (!Palette.NeedsBackground(theme) || !CommandHelpers.Interactive(output) || !output.Console.Profile.Capabilities.Ansi
            || output.Console.Profile.Capabilities.ColorSystem == ColorSystem.NoColors || output.OutputRedirected || output.InputRedirected
            || Environment.GetEnvironmentVariable("TERM") is "linux")
            return (EnvironmentPalette(theme), keys);
        var background = new TerminalBackground(keys, output.Writer, TimeProvider.System);
        try { return (await background.IsLightAsync(cancellationToken) is { } light ? Palette.For(theme, light) : EnvironmentPalette(theme), background); }
        catch (IOException) { return (EnvironmentPalette(theme), background); }
    }

    /// <summary>
    /// The palette without asking the terminal, for commands that only print something: reading the answer would take
    /// away what the user already typed for the shell.
    /// </summary>
    internal static Palette EnvironmentPalette(ColorTheme theme) => Palette.For(theme, FromEnvironment(Environment.GetEnvironmentVariable("COLORFGBG")));

    /// <returns>Null when the terminal does not say.</returns>
    internal async Task<bool?> IsLightAsync(CancellationToken cancellationToken)
    {
        // Reading first also turns off the echo, which would print the answer.
        ReadAvailable();
        await terminal.WriteAsync(Question.AsMemory(), CancellationToken.None);
        await terminal.FlushAsync(CancellationToken.None);
        answerExpected = true;
        asked = time.GetTimestamp();
        while (time.GetElapsedTime(asked) < Limit && !cancellationToken.IsCancellationRequested)
        {
            ReadAvailable();
            if (featuresAnswered) break;
            await Task.Delay(TimeSpan.FromMilliseconds(10), time, CancellationToken.None);
        }
        return Parse(answer.ToString());
    }

    public bool TryReadKey(out ConsoleKeyInfo key)
    {
        ReadAvailable();
        return typed.TryDequeue(out key);
    }

    private void ReadAvailable()
    {
        while (keys.TryReadKey(out ConsoleKeyInfo key))
        {
            Sort(key);
            lastPiece = time.GetTimestamp();
        }
        TimeSpan waited = time.GetElapsedTime(lastPiece);
        if (held.Count > 0 && waited >= (held[^1].KeyChar == '\e' ? EscapeGap : Gap)) Release();
        if (inAnswer && waited >= Gap) inAnswer = false;
        if (answerExpected && !inAnswer && held.Count == 0 && time.GetElapsedTime(asked) >= Expected) answerExpected = false;
    }

    /// <summary>Tells the answers <c>ESC ]11;color ESC \</c> and <c>ESC [?numbers c</c> from typed keys, one key at a time.</summary>
    private void Sort(ConsoleKeyInfo key)
    {
        char character = key.KeyChar;
        if (inAnswer)
        {
            if (inFeatures ? char.IsAsciiDigit(character) || character is ';' or 'c' : char.IsAsciiLetterOrDigit(character) || character is ';' or ':' or '/' or '#' or '\a')
            {
                answer.Append(character);
                if (inFeatures && character == 'c') { inAnswer = false; featuresAnswered = true; }
                else if (character == '\a') { inAnswer = false; colorAnswered = true; }
                // The color can come last, when something between here and the terminal answers for its features.
                if (colorAnswered && featuresAnswered) answerExpected = false;
                return;
            }
            inAnswer = false;
        }
        if (!answerExpected) { typed.Enqueue(key); return; }
        switch (held.Count == 0 ? '\0' : held[^1].KeyChar)
        {
            case '\e' when character == '\\' && answer.Length > 0: held.Clear(); EndColor(); return;
            case '\e' when character is ']' or '[': held.Add(key); return;
            // Without the Escape too, because it may have been passed on as a key before the rest arrived.
            case ']' when character == '1':
            case '[' when character == '?':
                answer.Append(held[^1].KeyChar).Append(character);
                held.Clear();
                inAnswer = true;
                inFeatures = character == '?';
                return;
        }
        Release();
        // Escape and the next character can arrive as one key with Alt.
        if (key.Modifiers.HasFlag(ConsoleModifiers.Alt) && character == '\\' && answer.Length > 0) { EndColor(); return; }
        if (character is '\e' or ']' or '[') held.Add(key);
        else typed.Enqueue(key);
    }

    private void EndColor()
    {
        colorAnswered = true;
        if (featuresAnswered) answerExpected = false;
    }

    private void Release()
    {
        foreach (ConsoleKeyInfo key in held) typed.Enqueue(key);
        held.Clear();
    }

    internal static bool? Parse(string answer)
    {
        Match color = Background().Match(answer);
        if (!color.Success) return null;
        double Part(string name)
        {
            string digits = color.Groups[name].Value;
            return int.Parse(digits, NumberStyles.HexNumber, CultureInfo.InvariantCulture) / (Math.Pow(16, digits.Length) - 1);
        }
        return 0.299 * Part("r") + 0.587 * Part("g") + 0.114 * Part("b") > 0.5;
    }

    /// <summary>Some terminals name their colors in <c>COLORFGBG</c>, such as <c>0;15</c>; the last number is the background.</summary>
    internal static bool? FromEnvironment(string? value) =>
        int.TryParse(value?.Split(';')[^1], NumberStyles.None, CultureInfo.InvariantCulture, out int background) && background < 16 ? background is 7 or > 8 : null;

    [GeneratedRegex(@"11;rgba?:(?<r>[0-9a-fA-F]{1,4})/(?<g>[0-9a-fA-F]{1,4})/(?<b>[0-9a-fA-F]{1,4})", RegexOptions.CultureInvariant)]
    private static partial Regex Background();
}
