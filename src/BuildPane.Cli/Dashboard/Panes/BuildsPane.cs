using BuildPane.Core.Models;
using Spectre.Console;
using Spectre.Console.Rendering;

namespace BuildPane.Cli.Dashboard.Panes;

internal static class BuildsPane
{
    public static IRenderable Render(BuildsViewState view, int height, int width, DateTimeOffset now, IReadOnlyList<JobAlert> alerts)
    {
        int available = Math.Max(1, height - (height >= 3 ? 2 : 1));
        int contentWidth = Math.Max(0, width - (height >= 3 && width >= 3 ? 2 : 0));
        if (view.Start.IsOpen) return WorkflowStartPane.Render(view.Start, height, width);
        return view.Opened is { } run ? Run(view, run, height, available, contentWidth, now) : List(view, height, available, contentWidth, now, alerts);
    }

    /// <summary>Alerts about jobs that no runner has yet belong to this tab.</summary>
    internal static bool IsQueued(JobAlert alert) => alert.Kind is JobAlertKind.Waiting or JobAlertKind.NoMatchingRunner;

    /// <summary>GitHub has the log of a job once it has finished.</summary>
    internal static bool HasLog(WorkflowJob job) => job.State is not (BuildState.Queued or BuildState.Waiting or BuildState.Running);

    /// <summary>One line for an error, with the time GitHub can be asked again.</summary>
    internal static string Describe(BuildsError error) =>
        error.RetryAt is { } retry ? $"{error.Message} Next try at {retry.ToLocalTime():HH:mm}." : error.Message;

    private static PaneContent List(BuildsViewState view, int height, int available, int width, DateTimeOffset now, IReadOnlyList<JobAlert> alerts)
    {
        BuildsSnapshot? snapshot = view.Snapshot;
        var lines = new List<PaneLine>();
        Question(view, lines, width);
        if (snapshot is null) lines.Add(PaneLine.Text(" Builds are not available here."));
        else if (!snapshot.Loaded) lines.Add(PaneLine.Text(" Asking GitHub for builds...", Color.Grey));
        else
        {
            foreach (string message in snapshot.Errors.Select(Describe).Distinct().Take(available >= 8 ? 2 : 1))
                lines.Add(PaneLine.Text(PaneContent.Shorten(" " + message, width), Color.Yellow));
            if (snapshot.RepositoryCount == 0 && snapshot.Errors.Count == 0)
            {
                lines.Add(PaneLine.Text(" No repositories to show."));
                lines.Add(PaneLine.Text(" Add a runner, or list them under settings.repositories in config.json.", Color.Grey));
            }
            else if (snapshot.Runs.Count == 0 && snapshot.Errors.Count == 0) lines.Add(PaneLine.Text(" No builds yet.", Color.Grey));
        }
        foreach (JobAlert alert in alerts.Where(IsQueued).Take(available >= 14 ? 3 : available >= 6 ? 1 : 0))
            lines.Add(PaneLine.Text(" ! " + Display.Alert(alert, Math.Max(0, width - 3)), Color.Yellow));
        bool hint = available >= 5;
        int rows = Math.Max(0, available - lines.Count - (hint ? 1 : 0));
        int count = snapshot?.Runs.Count ?? 0;
        int start = Start(view.RunIndex, count, rows);
        int end = Math.Min(count, start + rows);
        int repositoryWidth = count == 0 ? 0 : Math.Min(snapshot!.Runs.Max(run => PaneContent.Cells(run.Repository.ToString())), width / 4);
        for (int index = start; index < end; index++) lines.Add(Row(snapshot!.Runs[index], index == view.RunIndex, repositoryWidth, width, now));
        if (hint)
        {
            while (lines.Count < available - 1) lines.Add(PaneLine.Text(""));
            string position = count > rows ? $"{start + 1}-{end} of {count} " : "";
            string updated = snapshot is { UpdatedAt: { } at, Errors.Count: > 0 } ? $"  Updated {Display.Relative(at, now)}" : "";
            lines.Add(new(new Fragment(" Enter jobs  [O] browser  [X] rerun  [C] cancel  [W] start" + updated, Color.Grey), new Fragment(position, Color.Grey, Right: true)));
        }
        return new PaneContent(Title(view, "Builds on GitHub", height, width), lines, height);
    }

    private static PaneLine Row(WorkflowRun run, bool selected, int repositoryWidth, int width, DateTimeOffset now)
    {
        string repository = Pad(PaneContent.Shorten(run.Repository.ToString(), repositoryWidth), repositoryWidth);
        string time = Time(run, now);
        int budget = Math.Max(0, width - 4 - repositoryWidth - PaneContent.Cells(time) - 2);
        string attempt = run.Attempt > 1 ? $" (attempt {run.Attempt})" : "";
        string name = PaneContent.Shorten($"{run.Workflow} #{run.RunNumber}{attempt}", budget);
        int left = budget - PaneContent.Cells(name) - 2;
        string about = left >= 6 ? "  " + PaneContent.Shorten($"{run.Branch ?? "-"}  {run.Title}", left) : "";
        return new(new Fragment(selected ? ">" : " ", Color.Cyan1, true), new Fragment(Display.Build(run.State, now) + " ", Display.BuildColor(run.State)),
            new Fragment(repository + "  ", Color.White, selected), new Fragment(name, Color.White, selected), new Fragment(about, Color.Grey),
            new Fragment(time, Color.Grey, Right: true));
    }

    private static PaneContent Run(BuildsViewState view, WorkflowRun run, int height, int available, int width, DateTimeOffset now)
    {
        var lines = new List<PaneLine>();
        Question(view, lines, width);
        lines.Add(new(new Fragment($" {Display.Build(run.State, now)} {run.State} ", Display.BuildColor(run.State), true),
                new Fragment($" {run.Repository}  {run.Workflow} #{run.RunNumber}", Color.White, true, Link: run.Url), new Fragment(Time(run, now), Color.Grey, Right: true)));
        if (available >= 6) lines.Add(PaneLine.Text(PaneContent.Shorten($" {run.Branch ?? "-"}  |  {run.Event ?? "-"}  |  by {run.Actor ?? "-"}  |  {run.Title}", width), Color.Grey));
        if (view.Snapshot is { JobsError: { } error } && view.Snapshot.JobsRunId == run.Id) lines.Add(PaneLine.Text(PaneContent.Shorten(" " + Describe(error), width), Color.Yellow));
        else if (view.Jobs.Count == 0)
            lines.Add(PaneLine.Text(view.Snapshot?.JobsRunId == run.Id ? " No jobs yet." : " Loading jobs...", Color.Grey));

        bool hint = available >= 5;
        int room = Math.Max(0, available - lines.Count - (hint ? 1 : 0));
        IReadOnlyList<WorkflowJob> jobs = view.Jobs;
        WorkflowJob? selected = view.SelectedJob;
        // The jobs get what they need up to half of the room; the steps of the selected one get the rest.
        int steps = selected is not { Steps.Count: > 0 } || room < 4 ? 0 : Math.Min(selected.Steps.Count + 1, Math.Max(room / 2, room - jobs.Count));
        int rows = room - steps;
        int start = Start(view.JobIndex, jobs.Count, rows);
        int end = Math.Min(jobs.Count, start + rows);
        for (int index = start; index < end; index++) lines.Add(Row(jobs[index], index == view.JobIndex, width, now));
        if (selected is not null && steps > 0) lines.AddRange(Steps(selected, steps, now));
        if (hint)
        {
            while (lines.Count < available - 1) lines.Add(PaneLine.Text(""));
            string position = jobs.Count > rows ? $"{start + 1}-{end} of {jobs.Count} " : "";
            string enter = selected is { RunnerKind: BuildRunnerKind.Local, State: BuildState.Running } ? "Enter live output" : selected is not null && HasLog(selected) ? "Enter log" : "Enter log in browser";
            lines.Add(new(new Fragment($" {enter}  Esc back  [O] browser  [X] rerun  [C] cancel", Color.Grey), new Fragment(position, Color.Grey, Right: true)));
        }
        return new PaneContent(Title(view, "Build", height, width), lines, height);
    }

    private static PaneLine Row(WorkflowJob job, bool selected, int width, DateTimeOffset now)
    {
        string time = job.StartedAt is { } started && job.State is not (BuildState.Queued or BuildState.Waiting or BuildState.Skipped)
            ? $" {Display.Duration((job.CompletedAt ?? now) - started)} " : " ";
        string runner = job.RunnerKind switch
        {
            BuildRunnerKind.Local => $"local: {job.RunnerId}",
            BuildRunnerKind.GitHubHosted => $"GitHub: {(job.Labels.Count > 0 ? string.Join(", ", job.Labels) : job.RunnerName)}",
            BuildRunnerKind.OtherSelfHosted => $"self-hosted: {job.RunnerName}",
            _ => job.State is BuildState.Queued or BuildState.Waiting ? $"needs {string.Join(", ", job.Labels)}" : "",
        };
        int room = Math.Max(0, width - 3 - PaneContent.Cells(time));
        string place = PaneContent.Shorten(runner, room / 2);
        string name = PaneContent.Shorten(job.Name, Math.Max(0, room - PaneContent.Cells(place) - 2));
        return new(new Fragment(selected ? ">" : " ", Color.Cyan1, true), new Fragment(Display.Build(job.State, now) + " ", Display.BuildColor(job.State)),
            new Fragment(name, Color.White, selected), new Fragment("  " + place, job.RunnerKind == BuildRunnerKind.Local ? Color.Cyan1 : Color.Grey),
            new Fragment(time, Color.Grey, Right: true));
    }

    private static IEnumerable<PaneLine> Steps(WorkflowJob job, int rows, DateTimeOffset now)
    {
        int shown = Math.Min(job.Steps.Count, rows - 1);
        int focus = job.Steps.ToList().FindIndex(step => step.State is BuildState.Running or BuildState.Failed);
        if (focus < 0) focus = job.Steps.Count - 1;
        int start = Math.Max(0, Math.Min(focus - shown + 2, job.Steps.Count - shown));
        yield return new(new Fragment($"  Steps ({job.Steps.Count(step => step.CompletedAt is not null)}/{job.Steps.Count})", Color.Grey, true),
            new Fragment(shown < job.Steps.Count ? $"  +{job.Steps.Count - shown} more" : "", Color.Grey));
        foreach (WorkflowStep step in job.Steps.Skip(start).Take(shown))
        {
            string time = step.StartedAt is { } started && step.State is not (BuildState.Queued or BuildState.Skipped) ? Display.Duration((step.CompletedAt ?? now) - started) : "-";
            yield return new(new Fragment($"   {Display.Build(step.State, now)} ", Display.BuildColor(step.State)), new Fragment(step.Name),
                new Fragment($" {time} ", Color.Grey, Right: true));
        }
    }

    private static void Question(BuildsViewState view, List<PaneLine> lines, int width)
    {
        if (Ask(view, width) is { } question) lines.Add(PaneLine.Text(question, Color.Yellow, true));
        else if (view.Message is { } message) lines.Add(PaneLine.Text(" " + message, Color.Yellow));
    }

    /// <summary>The question comes first, and without room for a line it replaces the title, because Y acts on it.</summary>
    private static string Title(BuildsViewState view, string title, int height, int width) => height < 3 && Ask(view, width) is { } question ? question : title;

    private static string? Ask(BuildsViewState view, int width)
    {
        if (view.Confirming is not var (action, run)) return null;
        const string answers = " [Y] Yes  [N/Esc] No";
        string verb = action == BuildAction.CancelRun ? " Cancel " : " Rerun failed jobs of ";
        string number = $" #{run.RunNumber}?";
        return verb + PaneContent.Shorten(run.Workflow, Math.Max(0, width - PaneContent.Cells(verb + number + answers))) + number + answers;
    }

    private static string Time(WorkflowRun run, DateTimeOffset now) =>
        $"{(Display.BuildElapsed(run, now) is { } elapsed ? Display.Duration(elapsed) : "")}{Display.Relative(run.CreatedAt, now).PadLeft(8)} ";

    private static int Start(int selected, int count, int rows) => Math.Max(0, Math.Min(selected - rows / 2, count - rows));
    private static string Pad(string text, int width) => text + new string(' ', Math.Max(0, width - PaneContent.Cells(text)));
}
