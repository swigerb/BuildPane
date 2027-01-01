using Spectre.Console;
using Spectre.Console.Rendering;
using Spectre.Console.Testing;

namespace BuildPane.Tests.Cli;

/// <summary>A <see cref="TestConsole"/> whose output can be read while a dashboard still writes to it.</summary>
internal sealed class LiveConsole : IAnsiConsole
{
    private readonly System.Text.StringBuilder text = new();
    private readonly object gate;
    private readonly TestConsole console;

    internal LiveConsole(int width, int height)
    {
        console = new TestConsole().Width(width).Height(height);
        TextWriter writer = TextWriter.Synchronized(new StringWriter(text));
        gate = writer;
        Profile.Out = new Screen(writer, width, height);
    }

    // The synchronized writer locks itself for each write.
    internal string Output { get { lock (gate) return text.ToString(); } }
    internal LiveConsole Interactive() { console.Interactive(); return this; }

    public Profile Profile => console.Profile;
    public IAnsiConsoleCursor Cursor => console.Cursor;
    public IAnsiConsoleInput Input => console.Input;
    public IExclusivityMode ExclusivityMode => console.ExclusivityMode;
    public RenderPipeline Pipeline => console.Pipeline;
    public void Clear(bool home) => console.Clear(home);
    public void Write(IRenderable renderable) => console.Write(renderable);
    public void WriteAnsi(Action<AnsiWriter> action) => console.WriteAnsi(action);

    private sealed class Screen(TextWriter writer, int width, int height) : IAnsiConsoleOutput
    {
        public TextWriter Writer => writer;
        public bool IsTerminal => false;
        public int Width => width;
        public int Height => height;
        public void SetEncoding(System.Text.Encoding encoding) { }
    }
}
