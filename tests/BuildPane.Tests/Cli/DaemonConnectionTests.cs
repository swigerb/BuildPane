using BuildPane.Cli.Composition;
using BuildPane.Core.Abstractions;
using BuildPane.Core.Models;
using Microsoft.Extensions.Time.Testing;

namespace BuildPane.Tests.Cli;

public sealed class DaemonConnectionTests
{
    [Fact]
    public async Task Unresponsive_retries_for_ten_seconds_and_caps_the_final_attempt()
    {
        var time = new FakeTimeProvider();
        var bridge = new Bridge(time) { Next = _ => new(BridgeConnectStatus.Unresponsive, Message: "slow") };
        Task<BridgeConnection> running = DaemonConnection.ConnectAsync(bridge, time, TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
        for (int index = 0; index < 60 && !running.IsCompleted; index++)
        {
            time.Advance(TimeSpan.FromMilliseconds(200));
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }
        var result = await running.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Equal(BridgeConnectStatus.Unresponsive, result.Status);
        Assert.Equal("slow", result.Message);
        Assert.Equal(TimeSpan.FromSeconds(10), time.GetElapsedTime(bridge.Started));
        Assert.Equal(TimeSpan.FromSeconds(2), bridge.Timeouts[0]);
        Assert.True(bridge.Timeouts.Count > 2);
        Assert.All(bridge.Timeouts, timeout => Assert.InRange(timeout, TimeSpan.Zero, TimeSpan.FromSeconds(2)));
    }

    [Theory]
    [InlineData(BridgeConnectStatus.NotRunning)]
    [InlineData(BridgeConnectStatus.AccessDenied)]
    [InlineData(BridgeConnectStatus.IncompatibleVersion)]
    [InlineData(BridgeConnectStatus.Busy)]
    [InlineData(BridgeConnectStatus.Connected)]
    public async Task Other_statuses_return_immediately(BridgeConnectStatus status)
    {
        var time = new FakeTimeProvider();
        var bridge = new Bridge(time) { Next = _ => new(status) };
        var result = await DaemonConnection.ConnectAsync(bridge, time, TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);
        Assert.Equal(status, result.Status);
        Assert.Single(bridge.Timeouts);
        Assert.Equal(TimeSpan.Zero, time.GetElapsedTime(bridge.Started));
    }

    [Fact]
    public async Task Not_running_after_an_unresponsive_attempt_stops_retrying()
    {
        var time = new FakeTimeProvider();
        var bridge = new Bridge(time) { Next = attempt => new(attempt == 1 ? BridgeConnectStatus.Unresponsive : BridgeConnectStatus.NotRunning) };
        Task<BridgeConnection> running = DaemonConnection.ConnectAsync(bridge, time, TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);
        for (int index = 0; index < 10 && !running.IsCompleted; index++)
        {
            time.Advance(TimeSpan.FromMilliseconds(200));
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }
        Assert.Equal(BridgeConnectStatus.NotRunning, (await running).Status);
        Assert.Equal(2, bridge.Timeouts.Count);
    }

    [Fact]
    public async Task Cancellation_stops_retrying()
    {
        var time = new FakeTimeProvider();
        var bridge = new Bridge(time) { Next = _ => new(BridgeConnectStatus.Unresponsive) };
        using var cancellation = new CancellationTokenSource();
        Task<BridgeConnection> running = DaemonConnection.ConnectAsync(bridge, time, TimeSpan.FromSeconds(1), cancellation.Token);
        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
        Assert.Single(bridge.Timeouts);
    }

    private sealed class Bridge(FakeTimeProvider time) : IRunnerBridge
    {
        internal Func<int, BridgeConnection> Next { get; init; } = _ => new(BridgeConnectStatus.NotRunning);
        internal List<TimeSpan> Timeouts { get; } = [];
        internal long Started { get; } = time.GetTimestamp();
        public Task<BridgeConnection> ConnectAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
        {
            Timeouts.Add(timeout);
            var result = Next(Timeouts.Count);
            if (result.Status == BridgeConnectStatus.Unresponsive) time.Advance(timeout);
            return Task.FromResult(result);
        }
        public Task ServeAsync(IDashboardSource source, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}
