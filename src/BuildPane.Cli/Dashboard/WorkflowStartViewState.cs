using BuildPane.Core.Models;

namespace BuildPane.Cli.Dashboard;

public enum StartStep
{
    Closed,
    Repository,
    Workflow,
    Form,
    Confirm,
}

/// <summary>What the dashboard has to ask GitHub.</summary>
/// <param name="Ticket">Goes back with the answer, so that one that comes too late is ignored.</param>
/// <param name="Workflow">Null to list the workflows of the repository.</param>
/// <param name="Inputs">Null to read the workflow on the branch, or what to start it with.</param>
public sealed record StartRequest(int Ticket, GitHubRepository Repository, ManualWorkflow? Workflow = null, string? Branch = null, IReadOnlyDictionary<string, string>? Inputs = null);

/// <summary>Starting a workflow by hand on the Builds tab: repository, workflow, branch and inputs, and a question.</summary>
public sealed class WorkflowStartViewState
{
    private readonly List<StartRequest> requests = [];
    private readonly Dictionary<string, string> values = new(StringComparer.Ordinal);
    private int ticket;

    /// <summary>The branch that <see cref="Workflow"/> was read on; null when it can't be started there.</summary>
    private string? readBranch;
    private bool several;

    public StartStep Step { get; private set; }
    public bool IsOpen => Step != StartStep.Closed;
    public IReadOnlyList<GitHubRepository> Repositories { get; private set; } = [];
    public GitHubRepository? Repository { get; private set; }
    public StartableWorkflows? Available { get; private set; }
    public ManualWorkflow? Workflow { get; private set; }
    public string Branch { get; private set; } = "";
    public int Selected { get; private set; }

    /// <summary>The text of the selected row while it is typed.</summary>
    public string? Input { get; private set; }
    public string? Message { get; private set; }

    /// <summary>Whether an answer from GitHub is awaited.</summary>
    public bool Busy { get; private set; }

    /// <summary>First row of the summary above the question, which can be longer than the terminal is high.</summary>
    public int Top { get; private set; }

    /// <summary>Whether everything that would start has been on the screen, so that the question can be answered.</summary>
    public bool Seen { get; private set; }
    private int seen;
    private int summaryRows;
    private int summaryRoom;
    private int summaryWidth;

    /// <summary>Whether the terminal is too low for even one line of the summary.</summary>
    public bool NoRoom => Step == StartStep.Confirm && summaryRoom == 0;

    /// <summary>
    /// The input that was being typed is gone. The rest of the text is ignored until Enter or Esc, because its letters
    /// would work as keys of the dashboard.
    /// </summary>
    public bool Discarding { get; private set; }

    /// <summary>Called for each frame with the size of the summary and the rows that it has. Returns the first row to draw.</summary>
    public int ShowSummary(int rows, int room, int width)
    {
        // Another width breaks the lines differently.
        if (rows != summaryRows || width != summaryWidth) (seen, Top) = (0, 0);
        (summaryRows, summaryRoom, summaryWidth) = (rows, room, width);
        Top = Math.Clamp(Top, 0, Math.Max(0, rows - room));
        if (Top <= seen) seen = Math.Max(seen, Top + room);
        Seen = room > 0 && seen >= rows;
        return Top;
    }

    private void ResetSummary() { Seen = false; seen = summaryRows = summaryRoom = Top = 0; }

    /// <summary>In the form: the branch, the inputs, and the row that starts the workflow.</summary>
    public int Rows => Step switch
    {
        StartStep.Repository => Repositories.Count,
        StartStep.Workflow => Available?.Workflows.Count ?? 0,
        StartStep.Form => (Workflow?.Inputs.Count ?? 0) + 2,
        _ => 0,
    };

    public WorkflowInput? SelectedInput => Step == StartStep.Form && Selected > 0 && Selected <= Workflow!.Inputs.Count ? Workflow.Inputs[Selected - 1] : null;
    public string Value(WorkflowInput input) => values.GetValueOrDefault(input.Name) ?? Initial(input);

    /// <summary>What to send: everything but an input that was left empty and has no default to override.</summary>
    public IReadOnlyDictionary<string, string> Inputs => (Workflow?.Inputs ?? []).Where(input => Value(input).Length > 0 || !string.IsNullOrEmpty(input.Default)).ToDictionary(input => input.Name, Value);

    public IReadOnlyList<StartRequest> TakeRequests()
    {
        StartRequest[] taken = [.. requests];
        requests.Clear();
        return taken;
    }

    public void Open(IReadOnlyList<GitHubRepository> repositories, GitHubRepository? preferred)
    {
        Close();
        if (repositories.Count == 0) return;
        Repositories = repositories;
        several = repositories.Count > 1;
        Step = StartStep.Repository;
        Selected = Math.Max(0, preferred is null ? 0 : repositories.ToList().IndexOf(preferred));
        if (!several) Enter();
    }

    public void Close()
    {
        Step = StartStep.Closed;
        Discarding = false;
        ticket++;
        requests.Clear();
        values.Clear();
        Repository = null;
        Available = null;
        Workflow = null;
        Input = Message = readBranch = null;
        Busy = false;
        Selected = 0;
    }

    /// <summary>Goes back one step.</summary>
    public void Escape()
    {
        if (Discarding) { Discarding = false; Message = null; return; }
        if (Input is not null) { Input = null; return; }
        // What was sent cannot be taken back, but its result is still told.
        if (Step == StartStep.Confirm && Busy) return;
        Message = null;
        switch (Step)
        {
            case StartStep.Confirm: Step = StartStep.Form; Selected = Rows - 1; break;
            case StartStep.Form:
                Step = StartStep.Workflow;
                Selected = Math.Max(0, Available!.Workflows.ToList().FindIndex(workflow => workflow.Id == Workflow!.Id));
                Workflow = null;
                values.Clear();
                Drop();
                break;
            case StartStep.Workflow when several:
                Step = StartStep.Repository;
                Selected = Math.Max(0, Repositories.ToList().IndexOf(Repository!));
                Available = null;
                Drop();
                break;
            default: Close(); break;
        }
    }

    public void Move(int delta)
    {
        // Not past what has been shown, or keys that come faster than the frames would skip lines.
        if (Step == StartStep.Confirm) { Top = Math.Clamp(Top + Math.Clamp(delta, -Math.Max(1, summaryRoom), Math.Max(1, summaryRoom)), 0, Math.Max(0, Math.Min(seen, summaryRows - summaryRoom))); return; }
        if (Input is not null || Rows == 0) return;
        bool branch = Step == StartStep.Form && Selected == 0;
        Selected = Math.Clamp(Selected + delta, 0, Rows - 1);
        if (branch && Selected != 0) ReadBranch();
    }

    /// <summary>Goes to the next (1) or previous (-1) value of the selected row.</summary>
    public void Change(int direction)
    {
        if (Step != StartStep.Form || Input is not null) return;
        Message = null;
        if (Selected == 0)
        {
            IReadOnlyList<string> branches = Available!.Branches;
            int current = branches.ToList().IndexOf(Branch);
            Branch = branches[current < 0 ? 0 : (current + direction + branches.Count) % branches.Count];
        }
        else if (SelectedInput is { } input && Choices(input) is { Count: > 0 } choices)
        {
            int current = choices.ToList().IndexOf(Value(input));
            values[input.Name] = choices[current < 0 ? 0 : (current + direction + choices.Count) % choices.Count];
        }
    }

    public void Enter()
    {
        switch (Step)
        {
            case StartStep.Repository:
                Repository = Repositories[Selected];
                Step = StartStep.Workflow;
                Selected = 0;
                Message = null;
                Ask(new(0, Repository));
                break;
            case StartStep.Workflow when Rows > 0:
                Workflow = Available!.Workflows[Selected];
                values.Clear();
                Branch = readBranch = Available.DefaultBranch;
                Step = StartStep.Form;
                Selected = 0;
                Message = null;
                break;
            case StartStep.Form when Input is { } text:
                Input = null;
                if (Selected == 0) { if (text.Trim().Length > 0) Branch = text.Trim(); ReadBranch(); }
                else if (SelectedInput is { } input) { values[input.Name] = text; Message = input.Check(text); }
                break;
            case StartStep.Form when Selected == Rows - 1: Submit(); break;
            case StartStep.Form when Selected == 0: Input = Branch; break;
            case StartStep.Form when SelectedInput is { } chosen:
                if (Choices(chosen).Count > 0) Change(1);
                else Input = Value(chosen);
                break;
        }
    }

    public void Type(char value) { if (Input is { Length: < 2000 }) Input += value; }
    public void Erase() { if (Input is { Length: > 0 }) Input = Input[..^1]; }

    public void Confirm()
    {
        if (Step != StartStep.Confirm || Busy || !Seen) return;
        Message = "Starting...";
        Ask(new(0, Repository!, Workflow, Branch, Inputs));
    }

    /// <summary>An answer to the request with this ticket. False when nobody waits for it anymore.</summary>
    public bool Accept(StartRequest request, StartableWorkflows? available, ManualWorkflow? workflow, string? error)
    {
        if (request.Ticket != ticket || !Busy) return false;
        Busy = false;
        Message = error;
        if (request.Inputs is not null)
        {
            if (error is null) Close();
            else { Step = StartStep.Form; Selected = Rows - 1; }
        }
        else if (request.Workflow is null)
        {
            Available = available;
            if (available is { Workflows.Count: 0 }) Message = $"No workflow has a manual trigger (workflow_dispatch) on {available.DefaultBranch}.";
        }
        else if (workflow is not null)
        {
            // What was filled in stays, as far as the other branch has the same inputs.
            string? edited = SelectedInput?.Name;
            bool last = Selected == Rows - 1;
            Workflow = workflow;
            readBranch = request.Branch;
            foreach (string name in values.Keys.Where(name => workflow.Inputs.FirstOrDefault(input => input.Name == name) is not { } input || input.Check(values[name]) is not null).ToArray()) values.Remove(name);
            // Stay on the same input, which can be in another place now.
            int place = edited is null ? -1 : workflow.Inputs.ToList().FindIndex(input => input.Name == edited);
            Selected = last ? Rows - 1 : edited is null ? Selected : place + 1;
            if (Input is not null && edited is not null && (place < 0 || Choices(workflow.Inputs[place]).Count > 0))
            {
                Input = null;
                Discarding = true;
                Message = $"Enter goes on: {request.Branch} has " + (place < 0 ? $"no input '{edited}'." : $"fixed values for '{edited}'.");
            }
        }
        else Message = error ?? $"This workflow can't be started on {request.Branch}: the branch is missing, or has no manual trigger for it.";
        return true;
    }

    internal static IReadOnlyList<string> Choices(WorkflowInput input) => input.Type == WorkflowInputType.Boolean ? ["true", "false"] : input.Options;

    /// <summary>GitHub's page also starts with the first choice and with false.</summary>
    private static string Initial(WorkflowInput input) => input.Default ?? (input.Type switch
    {
        WorkflowInputType.Boolean => "false",
        WorkflowInputType.Choice when input.Options.Count > 0 => input.Options[0],
        _ => "",
    });

    private void Submit()
    {
        if (Busy) return;
        if (readBranch != Branch) { ReadBranch(); return; }
        for (int index = 0; index < Workflow!.Inputs.Count; index++)
            if (Workflow.Inputs[index].Check(Value(Workflow.Inputs[index])) is { } wrong)
            {
                Selected = index + 1;
                Message = wrong;
                return;
            }
        Message = null;
        Step = StartStep.Confirm;
        // Y counts only after a frame has shown the question.
        ResetSummary();
    }

    private void ReadBranch()
    {
        if (Branch == readBranch) { if (Busy) Drop(); Message = null; return; }
        Message = null;
        Ask(new(0, Repository!, Workflow, Branch));
    }

    private void Drop() { ticket++; Busy = false; }

    private void Ask(StartRequest request)
    {
        requests.Clear();
        requests.Add(request with { Ticket = ++ticket });
        Busy = true;
    }
}
