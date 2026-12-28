namespace BuildPane.Core.Models;

/// <summary>
/// An expected failure whose message is redacted and written for the user. Commands print it without a stack trace.
/// </summary>
public class BuildPaneException : Exception
{
    /// <summary>For scripts, one of <see cref="ErrorCodes"/>.</summary>
    public string Code { get; init; } = ErrorCodes.Failed;

    public BuildPaneException(string message)
        : base(message)
    {
    }

    public BuildPaneException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>Documented in docs/cli.md. Scripts depend on them, so a code never changes its meaning.</summary>
public static class ErrorCodes
{
    /// <summary>Any expected failure without a code of its own.</summary>
    public const string Failed = "failed";
    public const string InvalidArgument = "invalid_argument";

    /// <summary>The command would have to ask. The message names the option that supplies the answer.</summary>
    public const string InputRequired = "input_required";
    public const string NotFound = "not_found";
    public const string InvalidConfiguration = "invalid_configuration";

    /// <summary>gh is missing or signed out, or GitHub refused or did not answer.</summary>
    public const string GitHub = "github";
    public const string Daemon = "daemon";

    /// <summary>Some of several things were done; standard output says which.</summary>
    public const string Partial = "partial";
    public const string Canceled = "canceled";
    public const string Unexpected = "unexpected";
}

/// <summary>config.json is unreadable or invalid. The file is never overwritten in this case.</summary>
public sealed class ConfigException : BuildPaneException
{
    public ConfigException(string path, IReadOnlyList<string> errors) : base($"{path} is not valid: {string.Join("; ", errors)}")
    {
        Code = ErrorCodes.InvalidConfiguration;
        Errors = errors;
    }

    public IReadOnlyList<string> Errors { get; }
}

/// <summary>A runner token is required and none could be obtained without asking the user.</summary>
public sealed class RegistrationTokenRequiredException : BuildPaneException
{
    public RegistrationTokenRequiredException(string message) : base(message) => Code = ErrorCodes.GitHub;
}
