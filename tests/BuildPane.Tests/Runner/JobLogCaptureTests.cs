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
}
