namespace BuildPane.Core.Models;

/// <summary>
/// An expected failure whose message is redacted and written for the user. Commands print it without a stack trace.
/// </summary>
public class BuildPaneException : Exception
{
    public BuildPaneException(string message)
        : base(message)
    {
    }

    public BuildPaneException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>config.json is unreadable or invalid. The file is never overwritten in this case.</summary>
public sealed class ConfigException(string path, IReadOnlyList<string> errors)
    : BuildPaneException($"{path} is not valid: {string.Join("; ", errors)}")
{
    public IReadOnlyList<string> Errors { get; } = errors;
}

/// <summary>A runner token is required and none could be obtained without asking the user.</summary>
public sealed class RegistrationTokenRequiredException(string message) : BuildPaneException(message);
