using System.Collections.Concurrent;
using System.Threading.Channels;
using BuildPane.Cli.Commands;
using BuildPane.Cli.Composition;
using BuildPane.Cli.Machines;
using BuildPane.Core.Abstractions;
using BuildPane.Core.Models;
using BuildPane.Runner.Builds;
using Spectre.Console;
using Spectre.Console.Rendering;

namespace BuildPane.Cli.Dashboard;

/// <summary>What the Builds tab needs. The monitor runs for as long as the dashboard is open.</summary>
public sealed record BuildsAccess(BuildsMonitor Monitor, IBuildsClient Client, BrowserLauncher Browser, IWorkflowsClient? Workflows = null);

/// <param name="Monitor">Runs for as long as the dashboard is open. Null when no machines are configured.</param>
/// <param name="Problem">Why the configured machines could not be read.</param>
/// <param name="Name">Set when the source itself is another machine.</param>
/// <param name="ViewOnly">Whether that machine takes no changes from here.</param>
public sealed record MachinesAccess(MachinesMonitor? Monitor = null, string? Problem = null, string? Name = null, bool ViewOnly = false);

public sealed class DashboardApp(IAnsiConsole console, IDashboardSource source, IKeyReader keys, TimeProvider time, int logBufferLines = 2000,
    MinuteMultipliers? multipliers = null, NotificationSettings? notifications = null, IRunHistoryStore? history = null, RerunService? rerun = null,
    BuildsAccess? builds = null, Palette? palette = null, MachinesAccess? machines = null, IJobLogStore? jobLogs = null, IUpdateChecker? updates = null)
{
    /// <summary>Elapsed times and other clocks count in seconds.</summary>
    internal static readonly TimeSpan RedrawInterval = TimeSpan.FromSeconds(1);

    public async Task<string?> RunAsync(CancellationToken cancellationToken = default)
    {
        var view = new DashboardViewState(logBufferLines) { Mode = source.Mode, MinuteMultipliers = multipliers ?? new(), Machine = machines?.Name, MachineViewOnly = machines?.ViewOnly == true };
        view.Machines.Problem = machines?.Problem;
        var notifier = new JobNotifier(source.Current, time.GetUtcNow(), notifications ?? new());
        var hotkeys = new HotkeyController(keys);
        using var frameTimer = new PeriodicTimer(TimeSpan.FromMilliseconds(200), time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var logs = Channel.CreateBounded<LogEntry>(new BoundedChannelOptions(logBufferLines) { FullMode = BoundedChannelFullMode.DropOldest });
        Task reader = ReadLogsAsync(logs.Writer, linked.Token);
        var commands = new List<(DashboardCommand Request, Task<DashboardCommandResult> Task)>();
        Task? historyTask = null;
        Task? rerunTask = null;
        var logTasks = new List<Task>();
        Task<((string, Guid) Target, DashboardCommandResult Result)?>? processTask = null;
        var buildTasks = new List<Task>();
        CancellationTokenSource? buildLog = null;
        // Answers that change what is shown are applied between frames, not while keys are handled.
        var answers = new ConcurrentQueue<Action>();
        Task update = updates is null ? Task.CompletedTask : FindUpdateAsync(updates, linked.Token);
        Task monitor = builds is null ? Task.CompletedTask : Task.Run(() => builds.Monitor.RunAsync(linked.Token), CancellationToken.None);
        Task others = machines?.Monitor is { } following ? Task.Run(() => following.RunAsync(linked.Token), CancellationToken.None) : Task.CompletedTask;
        bool quitSent = false;
        bool reportedLogs = false;
        Task<string?> completion = source.Completion;
        bool machinesFailed = false;
        // Drawing is the most expensive part, so a frame in which nothing changed is left out.
        DateTimeOffset drawnAt = DateTimeOffset.MinValue;
        (object, object?, int, int, int) drawn = default;
        (object, object?, int, int, int) Shown() => (source.Current, builds?.Monitor.Current, Machines(), console.Profile.Width, console.Profile.Height);
        int Machines() => (machines?.Monitor?.Current ?? []).Aggregate(0, (hash, item) =>
            HashCode.Combine(hash, item.Status, item.Message, item.Snapshot is null ? 0 : System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(item.Snapshot)));
        // Something running has a symbol that moves.
        bool Moving() => source.Current.Runners.Any(runner => runner.CurrentJob is not null) || view.Machines.Items.Any(item => item.Snapshot?.Runners.Any(runner => runner.CurrentJob is not null) == true) ||
            view.Tab == DashboardTab.Builds && builds?.Monitor.Current.Runs.Any(run => run.State == BuildState.Running) == true;
        IRenderable Render()
        {
            try { return Draw(); }
            catch (Exception exception) when (view.Machines.Items.Any(item => item.Snapshot is not null))
            {
                // Runners may live in this process, so nothing another machine sends may end the dashboard.
                machinesFailed = true;
                view.Machines.Items = [];
                view.Machines.Problem = "The other machines are hidden, because one of them sent something that cannot be shown: " + exception.Message;
                return Draw();
            }
        }
        IRenderable Draw() => (palette ?? Palette.Dark).Apply(DashboardView.Render(WithQueueAlerts(source.Current), view, console.Profile.Width, console.Profile.Height, time.GetUtcNow()));
        // The daemon has no GitHub access, so whoever shows the alerts about queued jobs works them out.
        DashboardSnapshot WithQueueAlerts(DashboardSnapshot snapshot) =>
            builds?.Monitor.QueueAlerts(snapshot.Runners) is { Count: > 0 } queue ? snapshot with { Alerts = [.. snapshot.Alerts, .. queue] } : snapshot;
        void Notify()
        {
            DashboardSnapshot snapshot = WithQueueAlerts(source.Current);
            foreach (JobNotice notice in notifier.Poll(snapshot, time.GetUtcNow(), elsewhere: machines?.Name is null ? snapshot.DesktopNotifications : null))
                console.Profile.Out.Writer.Write($"\e]9;{notice.TerminalText}\a");
        }
        try
        {
            await console.Live(Render()).AutoClear(false).Overflow(VerticalOverflow.Ellipsis).StartAsync(async context =>
            {
                while (!linked.IsCancellationRequested)
                {
                    view.StampNotice(time.GetUtcNow());
                    view.ExpireNotice(time.GetUtcNow());
                    // Before any work that starts below can end, so the frame after its end is drawn as well.
                    bool changed = commands.Any(command => command.Task.IsCompleted) || processTask is { IsCompleted: true } || historyTask is { IsCompleted: true } || logTasks.Any(task => task.IsCompleted) ||
                        rerunTask is { IsCompleted: true } || buildTasks.Any(task => task.IsCompleted) || monitor.IsFaulted || !reportedLogs && reader.IsCompleted;
                    (object, object?, int, int, int) shown = Shown();
                    view.SyncHistory(source.Current);
                    view.Builds.Update(builds?.Monitor.Current, time.GetUtcNow());
                    if (!machinesFailed && machines?.Monitor is { } monitored) view.Machines.Items = monitored.Current;
                    Notify();
                    foreach (DashboardCommand command in hotkeys.Poll(source.Current, view))
                    {
                        commands.Add(Send(command, linked.Token));
                    }
                    changed |= hotkeys.KeysRead;
                    if (processTask is { IsCompleted: true })
                    {
                        if (await processTask is { } loaded) view.Processes.Update(loaded.Target, loaded.Result);
                        processTask = null;
                    }
                    if (processTask is null && view.Processes.RefreshDue(time.GetUtcNow()))
                    {
                        view.Processes.RefreshStarted(time.GetUtcNow());
                        processTask = LoadProcessesAsync(view.Processes.Target!.Value, linked.Token);
                    }
                    foreach (Guid id in hotkeys.HistoryRequests)
                    {
                        JobExecution? selected = view.SelectedHistoryJob(source.Current, id);
                        if (selected is not null)
                        {
                            if (history is null) view.SetHistoryDetail(selected.Id, selected);
                            else
                            {
                                historyTask = LoadHistoryAsync(selected, linked.Token);
                            }
                        }
                    }
                    foreach (Guid id in hotkeys.RerunRequests)
                    {
                        JobExecution? selected = view.SelectedHistoryJob(source.Current, id);
                        if (selected?.RunId is not long run) view.SetHistoryAction(id, "This run has no GitHub run ID.");
                        else if (rerun is null) view.SetHistoryAction(id, "Rerun is unavailable.");
                        else if (rerunTask is null || rerunTask.IsCompleted)
                        {
                            view.SetHistoryAction(id, "Requesting rerun of failed jobs...");
                            rerunTask = RerunAsync(id, run, linked.Token);
                        }
                        else view.SetHistoryAction(id, "Another rerun is already in progress; wait for it to finish.");
                    }
                    foreach (JobExecution job in hotkeys.LogRequests) logTasks.Add(LoadLogAsync(job, linked.Token));
                    foreach (Task done in logTasks.Where(task => task.IsCompleted).ToArray()) { logTasks.Remove(done); await done; }
                    hotkeys.ResetHistoryRequests();
                    builds?.Monitor.Open(view.Builds.Opened);
                    foreach ((long run, string url) in hotkeys.BrowserRequests) OpenBrowser(run, url);
                    foreach ((WorkflowRun run, BuildAction action) in hotkeys.BuildRequests)
                    {
                        view.Builds.SetMessage(run.Id, action == BuildAction.CancelRun ? "Requesting cancellation..." : "Requesting rerun of failed jobs...");
                        buildTasks.Add(ActAsync(run, action, linked.Token));
                    }
                    // Leaving a log ends its download.
                    if (buildLog is not null && (view.Builds.Log.Title is null || hotkeys.BuildLogRequests.Count > 0)) { await buildLog.CancelAsync(); buildLog.Dispose(); buildLog = null; }
                    if (hotkeys.BuildLogRequests is [.., { } wanted])
                    {
                        buildLog = CancellationTokenSource.CreateLinkedTokenSource(linked.Token);
                        buildTasks.Add(LoadBuildLogAsync(wanted, buildLog.Token));
                    }
                    hotkeys.ResetBuildRequests();
                    foreach (StartRequest request in view.Builds.Start.TakeRequests()) buildTasks.Add(StartWorkflowAsync(request, linked.Token));
                    foreach (string name in hotkeys.MachineRetries) machines?.Monitor?.Retry(name);
                    hotkeys.ResetMachineRetries();
                    foreach (Task done in buildTasks.Where(task => task.IsCompleted).ToArray()) { buildTasks.Remove(done); await done; }
                    if (monitor.IsFaulted) { view.SetNotice("Builds stopped updating: " + monitor.Exception.GetBaseException().Message); monitor = Task.CompletedTask; }
                    if (historyTask is { IsCompleted: true }) { await historyTask; historyTask = null; }
                    if (rerunTask is { IsCompleted: true }) { await rerunTask; rerunTask = null; }
                    while (answers.TryDequeue(out Action? answer)) { answer(); changed = true; }
                    while (logs.Reader.TryRead(out LogEntry? entry))
                    {
                        view.Logs.Add(entry);
                        changed = true;
                    }
                    if (source.Mode == DashboardMode.Local && !quitSent)
                    {
                        view.SetPersistentNotice(source.Current.Runners.Any(runner => runner.Status == RunnerStatus.Draining)
                            ? "Draining; waiting for the active job. Ctrl+C cancels it" : null);
                    }
                    if (hotkeys.QuitRequested && !quitSent)
                    {
                        if (source.Mode == DashboardMode.Attached)
                        {
                            break;
                        }
                        view.SetPersistentNotice("Draining; waiting for the active job. Ctrl+C cancels it");
                        commands.Add(Send(new DashboardCommand(DashboardCommandKind.Shutdown), linked.Token));
                        quitSent = true;
                        context.UpdateTarget(Render());
                    }
                    if (completion.IsCompleted)
                    {
                        break;
                    }
                    foreach ((bool pause, IReadOnlyList<string> runners) in hotkeys.AllRequests) _ = ChangeAllAsync(pause, runners, linked.Token);
                    hotkeys.ResetAllRequests();
                    for (int index = commands.Count - 1; index >= 0; index--)
                    {
                        if (commands[index].Task.IsCompleted)
                        {
                            (DashboardCommand request, Task<DashboardCommandResult> command) = commands[index];
                            try
                            {
                                DashboardCommandResult result = await command;
                                if (result is { Accepted: true, Message: { } note }) view.SetNotice(note);
                                if (!result.Accepted)
                                {
                                    view.SetNotice(result.Message ?? "Command was not accepted.");
                                    if (request.Kind == DashboardCommandKind.Shutdown)
                                    {
                                        quitSent = false; hotkeys.ResetQuit(); view.SetPersistentNotice(null);
                                    }
                                }
                            }
                            catch (Exception exception) when (exception is not OperationCanceledException || !linked.IsCancellationRequested)
                            {
                                view.SetNotice(exception.Message);
                                if (request.Kind == DashboardCommandKind.Shutdown)
                                {
                                    quitSent = false; hotkeys.ResetQuit(); view.SetPersistentNotice(null);
                                }
                            }
                            commands.RemoveAt(index);
                        }
                    }
                    if (!reportedLogs && reader.IsCompleted)
                    {
                        reportedLogs = true;
                        if (reader.IsFaulted) view.SetNotice(reader.Exception?.GetBaseException().Message ?? "Log stream failed.");
                    }
                    DateTimeOffset now = time.GetUtcNow();
                    if (changed || shown != drawn || now - drawnAt >= RedrawInterval || now < drawnAt || Moving())
                    {
                        context.UpdateTarget(Render());
                        (drawn, drawnAt) = (shown, now);
                    }
                    Task<bool> tick = frameTimer.WaitForNextTickAsync(linked.Token).AsTask();
                    if (await Task.WhenAny(tick, completion) == completion)
                    {
                        break;
                    }
                    if (!await tick)
                    {
                        break;
                    }
                }
            });
            Notify();
        }
        finally
        {
            await linked.CancelAsync();
            buildLog?.Dispose();
            await update;
            try { await monitor; }
            catch (OperationCanceledException) when (linked.IsCancellationRequested) { }
            catch (Exception) when (monitor.IsFaulted) { }
            try { await others; }
            catch (OperationCanceledException) when (linked.IsCancellationRequested) { }
            try { await reader; }
            catch (OperationCanceledException) when (linked.IsCancellationRequested) { }
            catch (Exception) when (reader.IsFaulted) { }
        }
        return completion.IsCompleted ? await completion : null;

        async Task FindUpdateAsync(IUpdateChecker checker, CancellationToken token)
        {
            try
            {
                string? told = null;
                while (true)
                {
                    if (await Task.Run(() => checker.FindAsync(ApplicationVersion.Value, token), token) is { } version && version.Text != told)
                    {
                        told = version.Text;
                        answers.Enqueue(() => { view.Update = version; view.SetNotice($"BuildPane {version} is available: {UpgradeAdvice.For(version)}"); });
                    }
                    // A dashboard can stay open for weeks. The checker asks GitHub once a day.
                    await Task.Delay(TimeSpan.FromHours(1), time, token);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        }

        async Task LoadHistoryAsync(JobExecution selected, CancellationToken token)
        {
            try
            {
                var jobs = await Task.Run(() => history!.QueryAsync(new() { Id = selected.Id, Limit = 1, IncludeExcerpt = true, IncludeSteps = true }, token), token);
                view.SetHistoryDetail(selected.Id, jobs.Count == 0 ? null : jobs[0], jobs.Count == 0 ? "No history is available for this run." : null);
            }
            catch (Exception exception) when (exception is not OperationCanceledException || !token.IsCancellationRequested)
            {
                view.SetHistoryDetail(selected.Id, null, "Could not load run history: " + exception.Message);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        }

        async Task LoadLogAsync(JobExecution job, CancellationToken token)
        {
            try
            {
                if (jobLogs is null) { answers.Enqueue(() => view.JobLog.Set(job.Id, null, machines?.Name is { } name ? $"The log is on {name}. Run 'buildpane logs' there." : "Logs are unavailable.")); return; }
                IReadOnlyList<JobLogLine>? lines = await Task.Run(() => jobLogs.ReadAsync(job, token), token);
                answers.Enqueue(() => view.JobLog.Set(job.Id, lines, lines is null ? "No full log was kept for this job." : lines.Count == 0 ? "The log is empty." : null));
            }
            catch (Exception exception) when (exception is not OperationCanceledException || !token.IsCancellationRequested) { answers.Enqueue(() => view.JobLog.Set(job.Id, null, "Could not read the log: " + exception.Message)); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        }

        async Task StartWorkflowAsync(StartRequest request, CancellationToken token)
        {
            StartableWorkflows? available = null;
            ManualWorkflow? workflow = null;
            string? error = null;
            try
            {
                IWorkflowsClient client = builds?.Workflows ?? throw new BuildPaneException("Workflows can't be started here.");
                if (request.Workflow is null) available = await Task.Run(() => client.GetStartableAsync(request.Repository, token), token);
                else if (request.Inputs is null) workflow = await Task.Run(() => client.GetOnBranchAsync(request.Repository, request.Workflow, request.Branch!, token), token);
                else await Task.Run(() => client.StartAsync(request.Repository, request.Workflow, request.Branch!, request.Inputs, token), token);
            }
            catch (Exception exception) when (exception is not OperationCanceledException || !token.IsCancellationRequested) { error = exception.Message; }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
            answers.Enqueue(() => view.Builds.Start.Accept(request, available, workflow, error));
            if (request.Inputs is null) return;
            view.SetNotice(error ?? $"Started {request.Workflow!.Name} on {request.Branch}.");
            if (error is not null) return;
            // GitHub lists the new run a moment later.
            for (int attempt = 0; attempt < 2; attempt++)
            {
                try { await Task.Delay(TimeSpan.FromSeconds(3), time, token); }
                catch (OperationCanceledException) { return; }
                builds!.Monitor.Refresh();
            }
        }

        async Task LoadBuildLogAsync(WorkflowJob job, CancellationToken token)
        {
            try
            {
                IReadOnlyList<JobLogLine>? lines = await Task.Run(() => builds!.Client.GetJobLogAsync(job.Repository, job.Id, token), token);
                answers.Enqueue(() => view.Builds.Log.Set(job.Id, lines, lines is null ? "GitHub has no log for this job, or not anymore." : lines.Count == 0 ? "The log is empty." : null));
            }
            catch (Exception exception) when (exception is not OperationCanceledException || !token.IsCancellationRequested) { answers.Enqueue(() => view.Builds.Log.Set(job.Id, null, "Could not get the log: " + exception.Message)); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        }

        async Task<((string, Guid) Target, DashboardCommandResult Result)?> LoadProcessesAsync((string RunnerId, Guid JobId) target, CancellationToken token)
        {
            try { return (target, await source.SendAsync(new(DashboardCommandKind.ListProcesses, target.RunnerId, JobId: target.JobId), token)); }
            catch (Exception exception) when (exception is not OperationCanceledException || !token.IsCancellationRequested) { return (target, new(false, exception.Message)); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return null; }
        }

        async Task RerunAsync(Guid id, long run, CancellationToken token)
        {
            try
            {
                await Task.Run(() => rerun!.RerunAsync(run, token), token);
                view.SetHistoryAction(id, "Requested rerun of failed jobs.");
            }
            catch (Exception exception) when (exception is not OperationCanceledException || !token.IsCancellationRequested)
            {
                view.SetHistoryAction(id, exception.Message);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        }

        void OpenBrowser(long run, string url)
        {
            try { builds!.Browser.Open(url); view.Builds.SetMessage(run, "Opened in the browser."); }
            catch (BuildPaneException exception) { view.Builds.SetMessage(run, exception.Message); }
        }

        async Task ActAsync(WorkflowRun run, BuildAction action, CancellationToken token)
        {
            try
            {
                await Task.Run(() => action == BuildAction.CancelRun ? builds!.Client.CancelRunAsync(run.Repository, run.Id, token)
                    : builds!.Client.RerunFailedJobsAsync(run.Repository, run.Id, token), token);
                view.Builds.SetMessage(run.Id, action == BuildAction.CancelRun ? "Requested cancellation." : "Requested rerun of failed jobs.");
                builds!.Monitor.Refresh();
            }
            catch (Exception exception) when (exception is not OperationCanceledException || !token.IsCancellationRequested) { view.Builds.SetMessage(run.Id, exception.Message); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        }

        async Task ChangeAllAsync(bool pause, IReadOnlyList<string> runners, CancellationToken token)
        {
            var sent = runners.Select(id => (Id: id, Send(new(pause ? DashboardCommandKind.PauseRunner : DashboardCommandKind.ResumeRunner, id), token).Item2)).ToArray();
            List<string> failed = [];
            string? hold = null;
            foreach ((string id, Task<DashboardCommandResult> task) in sent)
            {
                try
                {
                    DashboardCommandResult result = await task;
                    if (result.Accepted) hold ??= result.Message;
                    else failed.Add($"{id}: {result.Message ?? "not accepted"}");
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
                catch (Exception exception) { failed.Add($"{id}: {exception.Message}"); }
            }
            string verb = pause ? "Pausing" : "Resumed";
            answers.Enqueue(() => view.SetNotice(failed.Count > 0 ? $"{verb} {runners.Count - failed.Count} of {runners.Count} runners. {string.Join(" ", failed)}"
                : $"{verb} {Panes.Display.Count(runners.Count, "runner")}.{(hold is null ? "" : " " + hold)}"));
        }

        (DashboardCommand, Task<DashboardCommandResult>) Send(DashboardCommand command, CancellationToken token)
        {
            Task<DashboardCommandResult> task;
            try
            {
                // Only a runner of another machine has a slash in its ID, and it must never reach the daemon here.
                task = command.RunnerId?.Split('/', 2) is [var machine, var runner]
                    ? machines?.Monitor?.SendAsync(machine, command with { RunnerId = runner }, token) ?? Task.FromResult(new DashboardCommandResult(false, $"{machine} is not connected."))
                    : source.SendAsync(command, token);
            }
            catch (Exception exception) when (exception is not OperationCanceledException || !token.IsCancellationRequested)
            { task = Task.FromException<DashboardCommandResult>(exception); }
            return (command, task);
        }
    }

    private async Task ReadLogsAsync(ChannelWriter<LogEntry> writer, CancellationToken cancellationToken)
    {
        try
        {
            await foreach (LogEntry entry in source.ReadLogsAsync(cancellationToken))
            {
                await writer.WriteAsync(entry, cancellationToken);
            }
        }
        finally
        {
            writer.TryComplete();
        }
    }
}
