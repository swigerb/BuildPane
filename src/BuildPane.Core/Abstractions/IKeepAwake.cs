namespace BuildPane.Core.Abstractions;

/// <summary>Keeps this machine from going to sleep by itself. Choosing Sleep and closing the lid still work, and the screen can turn off.</summary>
public interface IKeepAwake
{
    /// <summary>Asks for it or gives it back. Repeating the current state does nothing. Ends by itself when this process ends, however it ends.</summary>
    /// <returns>Why the system refused, once for each request. Null when it agreed, or has no such thing.</returns>
    ValueTask<string?> SetAsync(bool awake);
}
