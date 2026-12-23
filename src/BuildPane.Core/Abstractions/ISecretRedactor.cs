using BuildPane.Core.Models;

namespace BuildPane.Core.Abstractions;

/// <summary>Thread-safe. Redacting twice gives the same result as redacting once.</summary>
public interface ISecretRedactor
{
    /// <summary>
    /// Masks known secrets and token patterns. An <c>::add-mask::</c> line also registers its value for later calls.
    /// </summary>
    string Redact(string text);

    /// <summary>Masks this value from now on. Values too short to mask safely are ignored.</summary>
    void AddSecret(string secret);
}
