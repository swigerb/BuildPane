using System.Text;
using BuildPane.Core.Models;
using BuildPane.Core.Redaction;
using BuildPane.Runner.Supervision;

namespace BuildPane.Tests.Runner;

public sealed class JobLogCaptureTests
{
    [Fact]
    public void Excerpt_bounds_lines_and_utf8_bytes_and_prefers_errors_and_warnings()
    {
        var capture = new JobLogCapture();
        var redactor = new SecretRedactor();
        capture.Add("##[error] earliest important", LogSeverity.Error, redactor);
        capture.Add("##[warning] important warning", LogSeverity.Warning, redactor);
        for (int i = 0; i < 100; i++) capture.Add("normal " + i, LogSeverity.Info, redactor);
        string excerpt = capture.Excerpt(redactor);
        Assert.Contains("earliest important", excerpt);
        Assert.Contains("important warning", excerpt);
        Assert.Contains("normal 99", excerpt);
        Assert.Equal(JobExecution.MaxExcerptLines, excerpt.Split('\n').Length);
        var large = new JobLogCapture();
        for (int i = 0; i < 80; i++) large.Add(new string('界', 2000) + i, LogSeverity.Warning, redactor);
        string bounded = large.Excerpt(redactor);
        Assert.True(Encoding.UTF8.GetByteCount(bounded) <= JobExecution.MaxExcerptBytes);
        Assert.True(bounded.Split('\n').Length <= JobExecution.MaxExcerptLines);
        Assert.Contains("79", bounded);
        Assert.Equal(bounded, Encoding.UTF8.GetString(Encoding.UTF8.GetBytes(bounded)));
    }

    [Fact]
    public void Late_masks_redact_previous_lines_and_do_not_leak()
    {
        var capture = new JobLogCapture();
        var redactor = new SecretRedactor();
        capture.Add("earlier e2e-masked-value", LogSeverity.Info, redactor);
        capture.Add("::add-mask::e2e-masked-value", LogSeverity.Warning, redactor);
        capture.Add("Bearer abc.def-123", LogSeverity.Error, redactor);
        string excerpt = capture.Excerpt(redactor);
        Assert.Contains("earlier ***", excerpt);
        Assert.DoesNotContain("e2e-masked-value", excerpt);
        Assert.DoesNotContain("abc.def-123", excerpt);
    }

    [Fact]
    public void Known_secrets_are_redacted_at_ingestion_even_if_the_global_redactor_evicts_them()
    {
        var capture = new JobLogCapture();
        var redactor = new SecretRedactor(2);
        redactor.AddSecret("configured-secret");
        capture.Add("earlier configured-secret", LogSeverity.Info, redactor);
        redactor.AddSecret("second-secret");
        redactor.AddSecret("third-secret");

        string excerpt = capture.Excerpt(redactor);
        Assert.Equal("earlier ***", excerpt);
        Assert.DoesNotContain("configured-secret", excerpt);
    }

    [Fact]
    public void A_jobs_own_masks_survive_other_jobs_eviction_and_apply_to_late_saves()
    {
        var capture = new JobLogCapture();
        var other = new JobLogCapture();
        var redactor = new SecretRedactor(2);
        capture.Add("earlier first-job-secret", LogSeverity.Info, redactor);
        capture.Add("split first-part second-part", LogSeverity.Info, redactor);
        capture.Add("::add-mask::first-job-secret", LogSeverity.Info, redactor);
        capture.Add("::add-mask::first-part%0Asecond-part", LogSeverity.Info, redactor);
        Assert.DoesNotContain("first-job-secret", capture.Excerpt(redactor));
        other.Add("::add-mask::other-secret-one", LogSeverity.Info, redactor);
        other.Add("::add-mask::other-secret-two", LogSeverity.Info, redactor);
        Assert.Equal("first-job-secret", redactor.Redact("first-job-secret"));

        capture.Add("late first-job-secret first-part second-part", LogSeverity.Error, redactor);
        string excerpt = capture.Excerpt(redactor);
        Assert.Contains("earlier ***", excerpt);
        Assert.Contains("split *** ***", excerpt);
        Assert.Contains("late *** *** ***", excerpt);
        Assert.DoesNotContain("first-job-secret", excerpt);
        Assert.DoesNotContain("first-part", excerpt);
        Assert.DoesNotContain("second-part", excerpt);
        Assert.Equal(excerpt, capture.Excerpt(redactor));
    }
}
