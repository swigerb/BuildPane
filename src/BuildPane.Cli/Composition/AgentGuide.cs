namespace BuildPane.Cli.Composition;

/// <summary>What <c>buildpane --skill</c> prints. It is part of the program, so it always matches the installed version.</summary>
internal static class AgentGuide
{
    internal static string Text { get; } = Load();

    private static string Load()
    {
        using var reader = new StreamReader(typeof(AgentGuide).Assembly.GetManifestResourceStream("agent-guide.md")!);
        return reader.ReadToEnd().ReplaceLineEndings("\n").Replace("{version}", ApplicationVersion.Value, StringComparison.Ordinal);
    }
}
