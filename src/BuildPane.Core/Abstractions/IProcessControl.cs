namespace BuildPane.Core.Abstractions;

/// <param name="CommandLine">Raw, so it may contain secrets. Null when it cannot be read.</param>
public sealed record ProcessDescription(string Name, string? CommandLine)
{
    public override string ToString() => $"ProcessDescription {{ Name = {Name} }}";
}

public interface IProcessControl
{
    /// <summary>Null when the process has ended or cannot be read.</summary>
    ProcessDescription? Describe(int id);

    /// <summary>Kills a process and everything below it.</summary>
    /// <param name="started">See <see cref="ProcessUsage.Started"/>; another process that has the id by now is left alone.</param>
    /// <returns>Null when it was ended, otherwise why not.</returns>
    string? EndTree(int id, long started);
}
