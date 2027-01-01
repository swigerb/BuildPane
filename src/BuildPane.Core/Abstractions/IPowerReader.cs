namespace BuildPane.Core.Abstractions;

public interface IPowerReader
{
    /// <summary>Null on a machine without a battery, and when the system doesn't say.</summary>
    ValueTask<PowerState?> ReadAsync(CancellationToken cancellationToken = default);
}

/// <param name="Percent">0-100, or null when it is unknown.</param>
public readonly record struct PowerState(bool OnBattery, int? Percent);
