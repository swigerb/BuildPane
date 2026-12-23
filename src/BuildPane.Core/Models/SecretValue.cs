using System.Diagnostics;

namespace BuildPane.Core.Models;

/// <summary>Holds a token so that logging or formatting it cannot reveal it. Deliberately not serializable.</summary>
[DebuggerDisplay("***")]
public sealed class SecretValue
{
    [DebuggerBrowsable(DebuggerBrowsableState.Never)]
    private readonly string _value;

    public SecretValue(string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        _value = value;
    }

    public string Reveal() => _value;

    public override string ToString() => "***";
}
