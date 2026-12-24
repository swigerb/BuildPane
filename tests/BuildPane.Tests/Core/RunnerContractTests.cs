using System.Runtime.InteropServices;
using BuildPane.Core.Models;

namespace BuildPane.Tests.Core;

public sealed class RunnerContractTests
{
    public static TheoryData<string, Architecture, string[]> Platforms => new()
    {
        { "WINDOWS", Architecture.X64, ["self-hosted", "Windows", "X64"] },
        { "LINUX", Architecture.Arm64, ["self-hosted", "Linux", "ARM64"] },
        { "OSX", Architecture.Arm64, ["self-hosted", "macOS", "ARM64"] },
        { "LINUX", Architecture.X86, ["self-hosted", "Linux", "X64"] },
    };

    [Theory]
    [MemberData(nameof(Platforms))]
    public void Effective_labels_start_with_the_ones_GitHub_assigns(string platform, Architecture architecture, string[] expected) =>
        Assert.Equal(expected, RunnerLabels.Effective([], OSPlatform.Create(platform), architecture));

    [Fact]
    public void Custom_labels_follow_in_order_without_duplicates() =>
        Assert.Equal(["self-hosted", "Linux", "X64", "gpu", "Large"],
            RunnerLabels.Effective(["gpu", "linux", "Large", "GPU", "SELF-HOSTED"], OSPlatform.Linux, Architecture.X64));

    [Theory]
    [InlineData("2.330.0", "2.331.0", true)]
    [InlineData("2.99.0", "2.100.0", true)]
    [InlineData("2.331.0", "v2.331.0", false)]
    [InlineData("2.331", "2.331.0", false)]
    [InlineData("2.332.0", "2.331.0", false)]
    [InlineData(null, "2.331.0", null)]
    [InlineData("2.331.0", null, null)]
    [InlineData("2.331.0", "latest", null)]
    [InlineData("2.331.0-beta", "2.332.0", null)]
    public void Runner_versions_compare_by_number_and_unknown_ones_are_not_updates(string? running, string? latest, bool? expected) =>
        Assert.Equal(expected, RunnerVersion.IsOutdated(running, latest));
}
