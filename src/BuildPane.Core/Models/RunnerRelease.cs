namespace BuildPane.Core.Models;

/// <param name="Version">Without a leading <c>v</c>.</param>
/// <param name="RuntimeId">For example <c>win-x64</c> or <c>osx-arm64</c>.</param>
/// <param name="Sha256">Lowercase hex published by GitHub. A release without a usable hash is never represented.</param>
public sealed record RunnerRelease(
    string Version,
    string RuntimeId,
    string AssetName,
    Uri DownloadUrl,
    long SizeBytes,
    string Sha256);

/// <param name="TotalBytes">Null when the server does not say.</param>
public sealed record DownloadProgress(long BytesReceived, long? TotalBytes);
