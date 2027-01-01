using BuildPane.Core.Configuration;
using BuildPane.Core.Models;

namespace BuildPane.Tests.Core;

public sealed class ConfigValidatorTests
{
    [Theory]
    [InlineData("api\n", "owner/repo", "_work", "runner", "label", "slug")]
    [InlineData("api", "../..", "_work", "runner", "label", "target")]
    [InlineData("api", "owner/..", "_work", "runner", "label", "target")]
    [InlineData("api", "owner/repo\n", "_work", "runner", "label", "target")]
    [InlineData("api", "owner/repo", "my work", "runner", "label", "Work directory")]
    [InlineData("api", "owner/repo", "_work", "runner\n", "label", "control")]
    [InlineData("api", "owner/repo", "_work", "runner", "one,two", "comma")]
    public void Rejects_values_that_misdirect_or_break_runner_scripts(string id, string target, string work, string name, string label, string message)
    {
        var runner = new RunnerProfile
        {
            Id = id, Name = name, Scope = RunnerScope.Repository, Target = target,
            InstallDirectory = Path.Combine(AppContext.BaseDirectory, "runner"), WorkDirectory = work, Labels = [label],
        };
        Assert.Contains(ConfigValidator.Validate(new BuildPaneConfig { Runners = [runner] }), error => error.Contains(message, StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData(-1, 30)]
    [InlineData(1_000_001, 30)]
    [InlineData(500, -1)]
    public void Rejects_impossible_limits_for_job_logs(int megabytes, int days)
    {
        var config = new BuildPaneConfig { Settings = new() { JobLogs = new() { Megabytes = megabytes, Days = days } } };
        Assert.Contains(ConfigValidator.Validate(config), error => error.Contains("Job logs", StringComparison.Ordinal));
    }
}
