namespace BuildPane.Cli.Doctor;

public enum DoctorSeverity
{
    Passed,
    Warning,
    Failed,
}

public sealed record DoctorResult(string Name, DoctorSeverity Severity, string Message);

public interface IDoctorCheck
{
    string Name { get; }
    Task<DoctorResult> CheckAsync(CancellationToken cancellationToken = default);
}
