using BuildPane.Core.Models;

namespace BuildPane.Cli.Doctor;

public sealed class DoctorRunner(IEnumerable<IDoctorCheck> checks)
{
    public async Task<IReadOnlyList<DoctorResult>> RunAsync(CancellationToken cancellationToken = default)
    {
        var results = new List<DoctorResult>();
        foreach (IDoctorCheck check in checks)
        {
            try
            {
                results.Add(await check.CheckAsync(cancellationToken));
            }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
            {
                string message = exception is TimeoutException or OperationCanceledException ? "Check timed out." : exception.Message;
                results.Add(new DoctorResult(check.Name, DoctorSeverity.Failed, message));
            }
        }
        return results;
    }
}
