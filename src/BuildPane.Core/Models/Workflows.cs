using System.Globalization;

namespace BuildPane.Core.Models;

public enum WorkflowInputType
{
    Text,
    Boolean,
    Choice,
    Number,
    Environment,
}

public sealed record WorkflowInput(string Name, WorkflowInputType Type)
{
    public string? Description { get; init; }
    public string? Default { get; init; }
    public bool Required { get; init; }

    /// <summary>The values to choose from. Empty for an environment when the account cannot list them.</summary>
    public IReadOnlyList<string> Options { get; init; } = [];

    /// <returns>Why GitHub would not take the value, or null.</returns>
    public string? Check(string? value)
    {
        if (string.IsNullOrEmpty(value)) return Required ? $"'{Name}' needs a value." : null;
        return Type switch
        {
            WorkflowInputType.Boolean when value is not ("true" or "false") => $"'{Name}' must be true or false.",
            WorkflowInputType.Number when !double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out _) => $"'{Name}' must be a number.",
            WorkflowInputType.Choice or WorkflowInputType.Environment when Options.Count > 0 && !Options.Contains(value, Type == WorkflowInputType.Environment ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal) => $"'{Name}' must be one of: {string.Join(", ", Options)}.",
            _ => null,
        };
    }
}

/// <summary>A workflow with a <c>workflow_dispatch</c> trigger.</summary>
public sealed record ManualWorkflow(long Id, string Name, string Path, IReadOnlyList<WorkflowInput> Inputs)
{
    public string File => Path[(Path.LastIndexOf('/') + 1)..];
}

/// <param name="Branches">The default branch first. GitHub's first hundred, so there can be others.</param>
public sealed record StartableWorkflows(GitHubRepository Repository, string DefaultBranch, IReadOnlyList<string> Branches, IReadOnlyList<ManualWorkflow> Workflows);
