using BuildPane.Cli.Composition;
using BuildPane.Core.Abstractions;
using BuildPane.Core.Models;

namespace BuildPane.Cli.Commands;

public sealed class VersionCommand(CommandOutput output, IUpdateChecker updates) : BuildPaneCommand<VersionSettings>(output)
{
    protected override async Task<int> RunAsync(VersionSettings settings, CancellationToken cancellationToken)
    {
        string current = ApplicationVersion.Value;
        ReleaseVersion? newer = settings.Check ? await updates.CheckAsync(current, cancellationToken) : null;
        string? advice = newer is null ? null : UpgradeAdvice.For(newer);
        if (settings.Json) Output.Json(new VersionOutput(current, settings.Check ? newer is not null : null, newer?.Text, advice, newer is null ? null : UpgradeAdvice.Page(newer)));
        else
        {
            Output.Line($"BuildPane {current}");
            if (newer is not null) Output.Raw($"BuildPane {newer} is available: {advice}");
            else if (settings.Check) Output.Line("This is the newest version.");
        }
        return 0;
    }
}

/// <param name="UpdateAvailable">Null when it was not checked.</param>
/// <param name="Upgrade">A command, or the address of the release.</param>
internal sealed record VersionOutput(string Version, bool? UpdateAvailable, string? Latest, string? Upgrade, string? ReleaseUrl);
