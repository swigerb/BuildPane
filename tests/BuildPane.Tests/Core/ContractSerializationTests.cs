using System.Text.Json;
using BuildPane.Core.Ipc;
using BuildPane.Core.Models;
using BuildPane.Core.Serialization;

namespace BuildPane.Tests.Core;

public class ContractSerializationTests
{
    [Fact]
    public void Omitted_config_values_keep_their_defaults()
    {
        const string json = """
            {
              // Hand-edited files may contain comments.
              "runners": [
                { "id": "api", "name": "API", "scope": "repository", "target": "octo/api", "installDirectory": "/r/api" },
              ],
              "settings": { "logBufferLines": 50 }
            }
            """;

        BuildPaneConfig config = JsonSerializer.Deserialize(json, DocumentJsonContext.Default.BuildPaneConfig)!;

        RunnerProfile runner = Assert.Single(config.Runners);
        Assert.Equal(BuildPaneConfig.CurrentSchemaVersion, config.SchemaVersion);
        Assert.True(runner.Enabled);
        Assert.Equal("_work", runner.WorkDirectory);
        Assert.Empty(runner.Labels);
        Assert.Equal(50, config.Settings.LogBufferLines);
        Assert.Equal(10, config.Settings.LowDiskThresholdGigabytes);
        Assert.Equal(new MinuteMultipliers { Linux = 1, Windows = 2, MacOS = 10 }, config.Settings.MinuteMultipliers);
        Assert.False(runner.Paused);
        Assert.Equal(new NotificationSettings { OnFailure = false, OnComplete = false }, config.Notifications);
    }

    [Fact]
    public void A_hello_without_a_revision_comes_from_revision_0()
    {
        var hello = Assert.IsType<HelloMessage>(JsonSerializer.Deserialize("""{"type":"hello","protocolVersion":1,"appVersion":"0.1.0"}""", WireJsonContext.Default.BridgeMessage));
        Assert.Equal(0, hello.Revision);
    }

    [Fact]
    public void Snapshot_survives_a_round_trip_as_a_bridge_message()
    {
        var now = new DateTimeOffset(2026, 12, 23, 20, 0, 0, TimeSpan.Zero);
        var job = new JobExecution
        {
            Id = Guid.NewGuid(),
            RunnerId = "api",
            JobName = "build",
            StartedAt = now,
            Steps = [new JobStep(1, "Checkout", StepStatus.Running, now)],
        };
        BridgeMessage message = new SnapshotMessage(new DashboardSnapshot
        {
            CapturedAt = now,
            StartedAt = now,
            Version = "1.0.0",
            ProcessId = 42,
            Runners =
            [
                new RunnerState
                {
                    RunnerId = "api",
                    Name = "API",
                    Target = "octo/api",
                    Status = RunnerStatus.Busy,
                    ChangedAt = now,
                    CurrentJob = job,
                },
            ],
        });

        string json = JsonSerializer.Serialize(message, WireJsonContext.Default.BridgeMessage);
        BridgeMessage? copy = JsonSerializer.Deserialize(json, WireJsonContext.Default.BridgeMessage);

        var snapshot = Assert.IsType<SnapshotMessage>(copy).Snapshot;
        RunnerState runner = Assert.Single(snapshot.Runners);
        Assert.Equal(RunnerStatus.Busy, runner.Status);
        Assert.Equal(job.Id, runner.CurrentJob!.Id);
        Assert.Equal(job.Steps, runner.CurrentJob.Steps);
        Assert.DoesNotContain('\n', json);
    }

    [Fact]
    public void Bridge_retains_empty_steps_for_old_and_new_peers()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        JobExecution job = new() { Id = Guid.NewGuid(), RunnerId = "api", JobName = "build", StartedAt = now };
        var message = new SnapshotMessage(new() { CapturedAt = now, StartedAt = now, Version = "1", ProcessId = 1,
            Runners = [new() { RunnerId = "api", Name = "API", Target = "octo/api", Status = RunnerStatus.Busy, ChangedAt = now, CurrentJob = job }],
            RecentRuns = [job] });
        string json = JsonSerializer.Serialize(message, WireJsonContext.Default.BridgeMessage);
        using var document = JsonDocument.Parse(json);
        JsonElement snapshot = document.RootElement.GetProperty("snapshot");
        Assert.Equal(0, snapshot.GetProperty("runners")[0].GetProperty("currentJob").GetProperty("steps").GetArrayLength());
        Assert.Equal(0, snapshot.GetProperty("recentRuns")[0].GetProperty("steps").GetArrayLength());
        string older = json.Replace("\"steps\":[],", "", StringComparison.Ordinal).Replace(",\"steps\":[]", "", StringComparison.Ordinal);
        Assert.DoesNotContain("\"steps\"", older);
        var restored = Assert.IsType<SnapshotMessage>(JsonSerializer.Deserialize(older, WireJsonContext.Default.BridgeMessage));
        Assert.Empty(Assert.Single(restored.Snapshot.Runners).CurrentJob!.Steps);
        Assert.Empty(Assert.Single(restored.Snapshot.RecentRuns).Steps);
    }
}
