using System.ComponentModel;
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
            catch (Exception exception) when (exception is BuildPaneException or IOException or UnauthorizedAccessException
                                              or HttpRequestException or Win32Exception or TimeoutException)
            {
                results.Add(new DoctorResult(check.Name, DoctorSeverity.Failed, exception.Message));
            }
        }
        return results;
    }
}
