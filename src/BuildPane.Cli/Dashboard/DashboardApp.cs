using System.Threading.Channels;
using BuildPane.Core.Abstractions;
using BuildPane.Core.Models;
using Spectre.Console;
using Spectre.Console.Rendering;

namespace BuildPane.Cli.Dashboard;

public sealed class DashboardApp(IAnsiConsole console, IDashboardSource source, IKeyReader keys, TimeProvider time)
{
    public async Task<string?> RunAsync(CancellationToken cancellationToken = default)
    {
        var view = new DashboardViewState { Mode = source.Mode };
        var hotkeys = new HotkeyController(keys);
        using var frameTimer = new PeriodicTimer(TimeSpan.FromMilliseconds(200), time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var logs = Channel.CreateBounded<LogEntry>(new BoundedChannelOptions(2000) { FullMode = BoundedChannelFullMode.DropOldest });
        Task reader = ReadLogsAsync(logs.Writer, linked.Token);
        var commands = new List<Task<DashboardCommandResult>>();
        bool quitSent = false;
        Task<string?> completion = source.Completion;
        IRenderable Render() => DashboardView.Render(source.Current, view, console.Profile.Width, console.Profile.Height, time.GetUtcNow());
        await console.Live(Render()).AutoClear(false).Overflow(VerticalOverflow.Ellipsis).StartAsync(async context =>
        {
            while (!linked.IsCancellationRequested)
            {
                foreach (DashboardCommand command in hotkeys.Poll(source.Current, view))
                {
                    commands.Add(source.SendAsync(command, linked.Token));
                }
                while (logs.Reader.TryRead(out LogEntry? entry))
                {
                    view.Logs.Add(entry);
                }
                if (hotkeys.QuitRequested && !quitSent)
                {
                    if (source.Mode == DashboardMode.Attached)
                    {
                        break;
                    }
                    commands.Add(source.SendAsync(new DashboardCommand(DashboardCommandKind.Shutdown), linked.Token));
                    quitSent = true;
                }
                if (completion.IsCompleted)
                {
                    break;
                }
                for (int index = commands.Count - 1; index >= 0; index--)
                {
                    if (commands[index].IsCompleted)
                    {
                        DashboardCommandResult result = await commands[index];
                        if (!result.Accepted)
                        {
                            view.SetNotice(result.Message ?? "Command was not accepted.");
                        }
                        commands.RemoveAt(index);
                    }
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
        await linked.CancelAsync();
        try
        {
            await reader;
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested)
        {
        }
        return completion.IsCompleted ? await completion : null;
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
