using BuildPane.Core.Models;

namespace BuildPane.Core.Abstractions;

/// <summary>Thread-safe. Redacting twice gives the same result as redacting once.</summary>
public interface ISecretRedactor
{
    /// <summary>
    /// Masks known secrets and token patterns. An <c>::add-mask::</c> line also registers its value in a separate bounded job-mask set.
    /// </summary>
    string Redact(string text);

    /// <summary>Masks this value from now on, evicting the oldest registered value when full. Values too short to mask safely are ignored.</summary>
    void AddSecret(string secret);
}
