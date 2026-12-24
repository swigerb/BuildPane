using System.Threading.Channels;
using BuildPane.Core.Abstractions;
using BuildPane.Core.Models;
using Spectre.Console;
using Spectre.Console.Rendering;

namespace BuildPane.Cli.Dashboard;

public sealed class DashboardApp(IAnsiConsole console, IDashboardSource source, IKeyReader keys, TimeProvider time, int logBufferLines = 2000, MinuteMultipliers? multipliers = null, NotificationSettings? notifications = null)
{
    public async Task<string?> RunAsync(CancellationToken cancellationToken = default)
    {
        var view = new DashboardViewState(logBufferLines) { Mode = source.Mode, MinuteMultipliers = multipliers ?? new() };
        var notifier = new JobNotifier(source.Current, time.GetUtcNow(), notifications ?? new());
        var hotkeys = new HotkeyController(keys);
        using var frameTimer = new PeriodicTimer(TimeSpan.FromMilliseconds(200), time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var logs = Channel.CreateBounded<LogEntry>(new BoundedChannelOptions(logBufferLines) { FullMode = BoundedChannelFullMode.DropOldest });
        Task reader = ReadLogsAsync(logs.Writer, linked.Token);
        var commands = new List<(DashboardCommand Request, Task<DashboardCommandResult> Task)>();
        bool quitSent = false;
        bool reportedLogs = false;
        Task<string?> completion = source.Completion;
        IRenderable Render() => DashboardView.Render(source.Current, view, console.Profile.Width, console.Profile.Height, time.GetUtcNow());
        void Notify()
        {
            foreach (string notification in notifier.Poll(source.Current, time.GetUtcNow()))
                console.Profile.Out.Writer.Write($"\e]9;{notification}\a");
        }
        try
        {
            await console.Live(Render()).AutoClear(false).Overflow(VerticalOverflow.Ellipsis).StartAsync(async context =>
            {
                while (!linked.IsCancellationRequested)
                {
                    view.StampNotice(time.GetUtcNow());
                    view.ExpireNotice(time.GetUtcNow());
                    Notify();
                    foreach (DashboardCommand command in hotkeys.Poll(source.Current, view))
                    {
                        commands.Add(Send(command, linked.Token));
                    }
                    while (logs.Reader.TryRead(out LogEntry? entry))
                    {
                        view.Logs.Add(entry);
                    }
                    if (source.Mode == DashboardMode.Local && !quitSent && source.Current.Runners.Any(runner => runner.Status == RunnerStatus.Draining))
                    {
                        view.SetPersistentNotice("Draining; waiting for the active job. Ctrl+C cancels it");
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
                    for (int index = commands.Count - 1; index >= 0; index--)
                    {
                        if (commands[index].Task.IsCompleted)
                        {
                            (DashboardCommand request, Task<DashboardCommandResult> command) = commands[index];
                            try
                            {
                                DashboardCommandResult result = await command;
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
                    context.UpdateTarget(Render());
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
            try { await reader; }
            catch (OperationCanceledException) when (linked.IsCancellationRequested) { }
            catch (Exception) when (reader.IsFaulted) { }
        }
        return completion.IsCompleted ? await completion : null;

        (DashboardCommand, Task<DashboardCommandResult>) Send(DashboardCommand command, CancellationToken token)
        {
            Task<DashboardCommandResult> task;
            try { task = source.SendAsync(command, token); }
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
