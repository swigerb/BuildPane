using System.Text.Json;
using System.Text.RegularExpressions;
using BuildPane.Cli.Dashboard;
using BuildPane.Core.Configuration;
using BuildPane.Core.Models;
using BuildPane.Core.Serialization;
using Microsoft.Extensions.Time.Testing;
using Spectre.Console;
using Spectre.Console.Rendering;
using Spectre.Console.Testing;

namespace BuildPane.Tests.Cli;

public sealed class ColorThemeTests
{
    private const string LightAnswer = "\e]11;rgb:ffff/fcfc/f0f0\e\\";
    private const string DarkAnswer = "\e]11;rgb:0c0c/0c0c/0c0c\a";
    private const string Features = "\e[?62;22c";

    public static TheoryData<ColorTheme, bool> Themes => new()
    {
        { ColorTheme.Dark, false }, { ColorTheme.Light, true }, { ColorTheme.Auto, false }, { ColorTheme.Auto, true },
        { ColorTheme.HighContrast, false }, { ColorTheme.HighContrast, true }, { ColorTheme.Colorblind, false }, { ColorTheme.Colorblind, true },
    };

    [Theory]
    [MemberData(nameof(Themes))]
    public void Text_has_enough_contrast_with_its_background(ColorTheme theme, bool light)
    {
        Palette palette = Palette.For(theme, light);
        double background = light ? 1 : 0;
        double least = theme == ColorTheme.HighContrast ? 7 : 4.5;
        foreach (Color color in new[] { palette.Text, palette.Muted, palette.Accent, palette.Good, palette.Caution, palette.Bad })
        {
            double text = Luminance(color);
            double contrast = (Math.Max(text, background) + 0.05) / (Math.Min(text, background) + 0.05);
            Assert.True(contrast >= least, $"{color} has a contrast of {contrast:0.0}.");
        }
    }

    [Theory]
    [MemberData(nameof(Themes))]
    public void Every_tab_only_uses_the_colors_of_the_theme_and_keeps_its_text(ColorTheme theme, bool light)
    {
        Palette palette = Palette.For(theme, light);
        Color[] allowed = [Color.Default, palette.Text, palette.Muted, palette.Accent, palette.Good, palette.Caution, palette.Bad];
        foreach ((int width, int height) in new[] { (160, 45), (80, 24), (10, 4), (1, 1) })
        foreach (DashboardTab tab in Enum.GetValues<DashboardTab>())
        {
            var view = new DashboardViewState();
            view.SelectTab(tab);
            view.Logs.Add(new(1, DateTimeOffset.UnixEpoch, "a", LogSource.Stdout, LogSeverity.Error, "broken"));
            var console = new TestConsole().Width(width).Height(height).SupportsUnicode(true);
            RenderOptions options = RenderOptions.Create(console, console.Profile.Capabilities);
            IRenderable plain = DashboardView.Render(Snapshot(), view, width, height, DateTimeOffset.UnixEpoch);
            Segment[] segments = palette.Apply(plain).Render(options, width).ToArray();
            Assert.All(segments, segment => Assert.Contains(segment.Style.Foreground, allowed));
            Assert.Equal(plain.Render(options, width).Select(segment => (segment.Text, segment.Style.Decoration)), segments.Select(segment => (segment.Text, segment.Style.Decoration)));
            Assert.All(Segment.SplitLines(segments), line => Assert.True(line.CellCount() <= width));
        }
    }

    [Fact]
    public void The_color_blind_theme_does_not_rely_on_red_and_green()
    {
        foreach (bool light in new[] { false, true })
        {
            Palette palette = Palette.For(ColorTheme.Colorblind, light);
            Assert.True(palette.Good.B > palette.Good.R && palette.Bad.R > palette.Bad.B, "Success is blue and failure orange.");
            Color[] colors = [palette.Text, palette.Muted, palette.Accent, palette.Good, palette.Caution, palette.Bad];
            Assert.Equal(colors.Length, colors.Distinct().Count());
        }
    }

    [Fact]
    public void Every_status_has_a_sign_of_its_own_without_color()
    {
        string Row(RunnerStatus status)
        {
            var view = new DashboardViewState();
            view.SelectTab(DashboardTab.Runners);
            DashboardSnapshot snapshot = Snapshot();
            var console = new TestConsole().Width(100).Height(30).SupportsUnicode(true);
            console.Write(DashboardView.Render(snapshot with { Runners = [snapshot.Runners[0] with { Status = status }] }, view, 100, 30, DateTimeOffset.UnixEpoch));
            return console.Output;
        }
        RunnerStatus[] all = Enum.GetValues<RunnerStatus>();
        Assert.Equal(all.Length, all.Select(Row).Distinct().Count());
    }

    [Theory]
    [InlineData("auto", ColorTheme.Auto)]
    [InlineData("dark", ColorTheme.Dark)]
    [InlineData("light", ColorTheme.Light)]
    [InlineData("high-contrast", ColorTheme.HighContrast)]
    [InlineData("colorblind", ColorTheme.Colorblind)]
    public void The_setting_uses_the_documented_names(string name, ColorTheme theme)
    {
        var config = JsonSerializer.Deserialize($$$"""{"settings":{"theme":"{{{name}}}"}}""", DocumentJsonContext.Default.BuildPaneConfig)!;
        Assert.Equal(theme, config.Settings.Theme);
        Assert.Contains($"\"{name}\"", JsonSerializer.Serialize(config, DocumentJsonContext.Default.BuildPaneConfig));
        Assert.Equal(ColorTheme.Auto, new BuildPaneConfig().Settings.Theme);
        Assert.Contains(ConfigValidator.Validate(new() { Settings = new() { Theme = (ColorTheme)9 } }), error => error.Contains("high-contrast", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(LightAnswer + Features, true)]
    [InlineData(DarkAnswer + Features, false)]
    [InlineData("\e]11;rgba:ff/ff/ff/ff\e\\" + Features, true)]
    [InlineData("\e]11;#ffffff\a" + Features, null)]
    [InlineData(Features, null)]
    public async Task The_terminal_is_asked_for_its_background(string answer, bool? light)
    {
        var terminal = new Terminal(answer);
        var background = new TerminalBackground(terminal, terminal.Output, new FakeTimeProvider());
        // Without waiting for the limit, because the clock stands still.
        Assert.Equal(light, await background.IsLightAsync(TestContext.Current.CancellationToken));
        terminal.Type("q");
        Assert.Equal("q", Keys(background));
    }

    [Fact]
    public async Task Typed_keys_are_kept_before_during_and_after_the_question()
    {
        var time = new FakeTimeProvider();
        var terminal = new Terminal("3" + LightAnswer + "d" + Features);
        terminal.Type("xy");
        var background = new TerminalBackground(terminal, terminal.Output, time);
        Assert.True(await background.IsLightAsync(TestContext.Current.CancellationToken));
        Assert.Equal("xy3d", Keys(background));

        terminal = new Terminal("");
        background = new TerminalBackground(terminal, terminal.Output, time);
        Assert.Null(await TimeOutAsync(background, time));
        // Without an answer, Escape and the brackets are only held for a moment.
        terminal.Type("r\e");
        Assert.Equal("r", Keys(background));
        time.Advance(TerminalBackground.EscapeGap);
        Assert.Equal("\e", Keys(background));
        terminal.Type("\e[d");
        Assert.Equal("\e[d", Keys(background));
        time.Advance(TimeSpan.FromSeconds(10));
        Assert.Equal("", Keys(background));
        terminal.Type("\e");
        Assert.Equal("\e", Keys(background));
    }

    [Theory]
    [InlineData(LightAnswer + Features, false)]
    [InlineData(LightAnswer + Features, true)]
    [InlineData(DarkAnswer + Features, false)]
    [InlineData(Features + LightAnswer, false)]
    [InlineData(Features + LightAnswer, true)]
    [InlineData(Features + DarkAnswer, false)]
    public async Task A_late_answer_is_never_a_key_wherever_it_is_split(string answer, bool alt)
    {
        for (int split = 0; split <= answer.Length; split++)
        {
            var time = new FakeTimeProvider();
            // .NET can report Escape and the next character as one key with Alt.
            var terminal = new Terminal(answer[..split]) { Alt = alt };
            var background = new TerminalBackground(terminal, terminal.Output, time);
            await TimeOutAsync(background, time);
            for (int poll = 0; poll < 3; poll++)
            {
                Assert.True(Keys(background) is "" or "\e", $"Split at {split}.");
                time.Advance(TimeSpan.FromMilliseconds(200));
            }
            terminal.Type(answer[split..] + "q");
            // The end of an answer without its beginning can leave a backslash, which does nothing.
            Assert.Equal("q", Keys(background).TrimStart('\\'));
            if (split < answer.Length) continue;
            terminal.Type("\e");
            Assert.Equal("\e", Keys(background));
        }
    }

    private static async Task<bool?> TimeOutAsync(TerminalBackground background, FakeTimeProvider time)
    {
        Task<bool?> asking = background.IsLightAsync(TestContext.Current.CancellationToken);
        while (!asking.IsCompleted) { time.Advance(TimeSpan.FromMilliseconds(50)); await Task.Delay(1, TestContext.Current.CancellationToken); }
        return await asking;
    }

    [Theory]
    [InlineData("0;15", true)]
    [InlineData("0;default;7", true)]
    [InlineData("15;0", false)]
    [InlineData("7;8", false)]
    [InlineData("15;default", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void Without_an_answer_the_environment_can_tell(string? value, bool? light) => Assert.Equal(light, TerminalBackground.FromEnvironment(value));

    [Fact]
    public void A_terminal_without_color_gets_none()
    {
        foreach (ColorTheme theme in Enum.GetValues<ColorTheme>())
        {
            var console = new TestConsole().Width(80).Height(24).SupportsAnsi(true).Colors(ColorSystem.NoColors).EmitAnsiSequences();
            console.Write(Palette.For(theme, true).Apply(DashboardView.Render(Snapshot(), new(), 80, 24, DateTimeOffset.UnixEpoch)));
            Assert.DoesNotMatch(new Regex(@"\x1b\[[0-9;]*(3[0-8]|9[0-7])[;m]"), console.Output);
        }
    }

    private static string Keys(TerminalBackground reader)
    {
        string keys = "";
        while (reader.TryReadKey(out ConsoleKeyInfo key)) keys += key.KeyChar;
        return keys;
    }

    private static double Luminance(Color color)
    {
        static double Part(byte value) => value / 255d is var part && part <= 0.04045 ? part / 12.92 : Math.Pow((part + 0.055) / 1.055, 2.4);
        return 0.2126 * Part(color.R) + 0.7152 * Part(color.G) + 0.0722 * Part(color.B);
    }

    private static DashboardSnapshot Snapshot()
    {
        DateTimeOffset now = DateTimeOffset.UnixEpoch;
        var job = new JobExecution { Id = Guid.NewGuid(), RunnerId = "a", JobName = "build", Repository = "o/r", StartedAt = now.AddMinutes(-5) };
        return new()
        {
            CapturedAt = now, StartedAt = now, Version = "1", ProcessId = 1,
            Runners = [.. Enum.GetValues<RunnerStatus>().Select((status, index) => new RunnerState { RunnerId = "runner-" + index, Name = "r", Target = "o/r", Status = status, ChangedAt = now })],
            RecentRuns = [.. Enum.GetValues<JobResult>().Select(result => job with { Id = Guid.NewGuid(), Result = result, CompletedAt = now })],
        };
    }

    private sealed class Terminal(string answer) : IKeyReader
    {
        private readonly Queue<char> typed = [];
        internal bool Alt { get; init; }
        internal TextWriter Output => new Answering(this, answer);
        internal void Type(string keys) { foreach (char key in keys) typed.Enqueue(key); }

        public bool TryReadKey(out ConsoleKeyInfo key)
        {
            bool found = typed.TryDequeue(out char character);
            bool alt = Alt && character == '\e' && typed.Count > 0;
            if (alt) character = typed.Dequeue();
            key = new(character, character == '\e' ? ConsoleKey.Escape : 0, false, alt, false);
            return found;
        }

        private sealed class Answering(Terminal terminal, string answer) : StringWriter
        {
            public override Task WriteAsync(ReadOnlyMemory<char> buffer, CancellationToken cancellationToken = default)
            {
                Assert.Equal(TerminalBackground.Question, buffer.ToString());
                terminal.Type(answer);
                return Task.CompletedTask;
            }
        }
    }
}
