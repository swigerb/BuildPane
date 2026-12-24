using BuildPane.Core.Models;
using BuildPane.Runner.Diagnostics;

namespace BuildPane.Tests.Runner;

public sealed class DiagnosticsParserTests
{
    [Theory]
    [InlineData("no longer exists on the server")]
    [InlineData("Listening for Jobs")]
    [InlineData("self-update tests")]
    [InlineData("Connect error")]
    public void Job_names_cannot_impersonate_status_messages(string name)
    {
        var parser = new DiagnosticsParser();
        Assert.Equal(name, Assert.IsType<JobStartedSignal>(parser.ParseOutput($"2026-12-23 20:53:48Z: Running job: {name}")).JobName);
        Assert.Equal(name, Assert.IsType<JobCompletedSignal>(parser.ParseOutput($"2026-12-23 20:53:48Z: Job {name} completed with result: Failed")).JobName);
        Assert.Null(parser.ParseOutput("Unrelated " + name));
    }

    [Fact]
    public void Parses_listener_and_worker_state_without_trusting_unrecognized_text()
    {
        var parser = new DiagnosticsParser();
        Assert.IsType<ListeningSignal>(parser.ParseOutput("2026-12-23 20:53:48Z: Listening for Jobs"));
        Assert.Equal(JobResult.Failed, Assert.IsType<JobCompletedSignal>(parser.ParseOutput("2026-12-23 20:55:10Z: Job build completed with result: Failed")).Result);
        Assert.IsType<RegistrationLostSignal>(parser.ParseOutput("registration has been deleted from the server"));
        Assert.Null(parser.ParseOutput("nothing"));
        var worker = parser.CreateWorkerLogParser();
        Assert.Equal("Run tests", Assert.IsType<StepStartedSignal>(Assert.Single(worker.Parse("[2026-12-23 20:54:05Z INFO StepsRunner] Processing step: DisplayName='Run tests'"))).Name);
        Assert.Equal(StepStatus.Failed, Assert.IsType<StepCompletedSignal>(Assert.Single(worker.Parse("[2026-12-23 20:54:09Z INFO StepsRunner] Step result: Failed"))).Status);
        Assert.IsType<StepStartedSignal>(Assert.Single(worker.Parse("[2026-12-23 20:54:09Z INFO StepsRunner] Processing step: DisplayName='Skip'")));
        Assert.Equal(StepStatus.Skipped, Assert.IsType<StepCompletedSignal>(Assert.Single(worker.Parse("[2026-12-23 20:54:09Z INFO StepsRunner] Skipping step due to condition evaluation."))).Status);
        Assert.IsType<StepStartedSignal>(Assert.Single(worker.Parse("[2026-12-23 20:54:09Z INFO StepsRunner] Processing step: DisplayName='Condition failed'")));
        Assert.Equal(StepStatus.Failed, Assert.IsType<StepCompletedSignal>(Assert.Single(worker.Parse("[2026-12-23 20:54:09Z INFO StepsRunner] Update job result with current step result 'Failed'."))).Status);
        Assert.IsType<StepStartedSignal>(Assert.Single(worker.Parse("[2026-12-23 20:54:09Z INFO StepsRunner] Processing step: DisplayName='No result'")));
        Assert.Equal(StepStatus.Unknown, Assert.IsType<StepCompletedSignal>(Assert.Single(worker.Parse("[2026-12-23 20:54:09Z INFO Worker] Job completed."))).Status);
    }

    [Fact]
    public void Cancelled_job_marks_the_running_step_cancelled_without_marking_ordinary_completion()
    {
        var worker = new DiagnosticsParser().CreateWorkerLogParser();
        worker.Parse("[2026-12-23 20:54:05Z INFO StepsRunner] Processing step: DisplayName='Wait to be cancelled'");
        Assert.Empty(worker.Parse("[2026-12-23 20:54:09Z INFO Worker] Cancellation/Shutdown message received."));
        Assert.Equal(StepStatus.Canceled, Assert.IsType<StepCompletedSignal>(Assert.Single(worker.Parse("[2026-12-23 20:54:11Z INFO Worker] Job completed."))).Status);
        worker.Parse("[2026-12-23 20:54:10Z INFO StepsRunner] Processing step: DisplayName='Next'");
        Assert.Equal(StepStatus.Unknown, Assert.IsType<StepCompletedSignal>(Assert.Single(worker.Parse("[2026-12-23 20:54:11Z INFO Worker] Job completed."))).Status);
    }

    [Theory]
    [InlineData("Succeeded", StepStatus.Succeeded)]
    [InlineData("Failed", StepStatus.Failed)]
    [InlineData("Skipped", StepStatus.Skipped)]
    public void Running_always_step_keeps_its_later_result_after_cancellation(string result, StepStatus expected)
    {
        var worker = new DiagnosticsParser().CreateWorkerLogParser();
        worker.Parse("[2026-12-23 20:54:05Z INFO StepsRunner] Processing step: DisplayName='Finish'");
        Assert.Empty(worker.Parse("[2026-12-23 20:54:09Z INFO Worker] Cancellation/Shutdown message received."));
        Assert.Equal(expected, Assert.IsType<StepCompletedSignal>(Assert.Single(worker.Parse($"[2026-12-23 20:54:10Z INFO StepsRunner] Step result: {result}"))).Status);
        Assert.Empty(worker.Parse("[2026-12-23 20:54:11Z INFO Worker] Job completed."));
    }
}
