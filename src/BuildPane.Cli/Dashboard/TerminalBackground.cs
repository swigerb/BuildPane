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

    private readonly Queue<ConsoleKeyInfo> waiting = [];
    private readonly StringBuilder answer = new();
    private bool answerExpected;
    private bool inAnswer;

    /// <summary>The palette for a theme, and the reader to use for keys from then on.</summary>
    internal static async Task<(Palette Palette, IKeyReader Keys)> PaletteAsync(CommandOutput output, IKeyReader keys, ColorTheme theme, CancellationToken cancellationToken)
    {
        if (!Palette.NeedsBackground(theme) || output.Console.Profile.Capabilities.ColorSystem == ColorSystem.NoColors)
            return (Palette.For(theme, null), keys);
        bool? light = null;
        // The Linux console prints questions that it does not know.
        if (CommandHelpers.Interactive(output) && output.Console.Profile.Capabilities.Ansi && !output.OutputRedirected && !output.InputRedirected
            && Environment.GetEnvironmentVariable("TERM") is not "linux")
        {
            var background = new TerminalBackground(keys, output.Writer, TimeProvider.System);
            light = await background.IsLightAsync(cancellationToken);
            keys = background;
        }
        return (Palette.For(theme, light ?? FromEnvironment(Environment.GetEnvironmentVariable("COLORFGBG"))), keys);
    }

    /// <returns>Null when the terminal does not say.</returns>
    internal async Task<bool?> IsLightAsync(CancellationToken cancellationToken)
    {
        // Reading first also turns off the echo, which would print the answer.
        if (keys.TryReadKey(out ConsoleKeyInfo typed)) waiting.Enqueue(typed);
        await terminal.WriteAsync(Question.AsMemory(), CancellationToken.None);
        await terminal.FlushAsync(CancellationToken.None);
        answerExpected = true;
        long started = time.GetTimestamp();
        while (time.GetElapsedTime(started) < Limit && !cancellationToken.IsCancellationRequested)
        {
            while (keys.TryReadKey(out ConsoleKeyInfo key))
            {
                Read(key);
                if (!answerExpected) return Parse(answer.ToString());
            }
            await Task.Delay(TimeSpan.FromMilliseconds(10), time, CancellationToken.None);
        }
        inAnswer = answer.Length > 0;
        return Parse(answer.ToString());
    }

    private void Read(ConsoleKeyInfo key)
    {
        answer.Append(key.KeyChar);
        if (Features().IsMatch(answer.ToString())) answerExpected = inAnswer = false;
    }

    public bool TryReadKey(out ConsoleKeyInfo key)
    {
        if (waiting.TryDequeue(out key)) return true;
        while (keys.TryReadKey(out key))
        {
            if (inAnswer) { Read(key); continue; }
            if (!answerExpected) return true;
            // Escape and the next character can arrive as one key with Alt.
            if (key.KeyChar is ']' or '[' && key.Modifiers.HasFlag(ConsoleModifiers.Alt)) { inAnswer = true; Read(key); continue; }
            if (key.Key != ConsoleKey.Escape && key.KeyChar != '\e' || !keys.TryReadKey(out ConsoleKeyInfo next)) return true;
            if (next.KeyChar is ']' or '[') { inAnswer = true; Read(next); continue; }
            waiting.Enqueue(next);
            return true;
        }
        // An answer comes in one piece; do not wait for the rest of a broken one.
        inAnswer = false;
        return false;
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

    [GeneratedRegex(@"\[\?[0-9;]*c", RegexOptions.CultureInvariant)]
    private static partial Regex Features();
}
