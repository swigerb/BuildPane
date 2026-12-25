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
        capture.Add("##[warning] important warning", LogSeverity.Warning, redactor);
        capture.Add("##[error] earliest important", LogSeverity.Error, redactor);
        for (int i = 0; i < 100; i++) capture.Add("normal " + i, LogSeverity.Info, redactor);
        string excerpt = capture.Excerpt(redactor);
        Assert.Contains("earliest important", excerpt);
        Assert.Contains("important warning", excerpt);
        Assert.DoesNotContain("normal 99", excerpt);
        var large = new JobLogCapture();
        for (int i = 0; i < 80; i++) large.Add(new string('界', 2000) + i, LogSeverity.Warning, redactor);
        string bounded = large.Excerpt(redactor);
        Assert.True(Encoding.UTF8.GetByteCount(bounded) <= JobExecution.MaxExcerptBytes);
        Assert.True(bounded.Split('\n').Length <= JobExecution.MaxExcerptLines);
        Assert.Contains("79", bounded);
        Assert.Equal(bounded, Encoding.UTF8.GetString(Encoding.UTF8.GetBytes(bounded)));
    }

    [Fact]
    public void Excerpt_keeps_context_before_the_first_error_when_later_steps_emit_many_lines()
    {
        var capture = new JobLogCapture();
        var redactor = new SecretRedactor();
        for (int i = 0; i < 50; i++) capture.Add($"before {i}", LogSeverity.Info, redactor);
        capture.Add("##[error]Process completed with exit code 1.", LogSeverity.Error, redactor);
        for (int i = 0; i < 300; i++) capture.Add($"cleanup {i}", LogSeverity.Info, redactor);
        capture.Add("##[error]later error", LogSeverity.Error, redactor);

        string excerpt = capture.Excerpt(redactor);
        string[] lines = excerpt.Split('\n');
        Assert.Equal("##[error]Process completed with exit code 1.", lines[^1]);
        Assert.Contains("before 30", lines);
        Assert.Contains("before 49", lines);
        Assert.DoesNotContain("cleanup", excerpt);
        Assert.DoesNotContain("later error", excerpt);
        Assert.True(lines.Length <= JobExecution.MaxExcerptLines);
    }

    [Fact]
    public void Early_test_failure_and_its_message_survive_thousands_of_passing_tests()
    {
        var capture = new JobLogCapture();
        var redactor = new SecretRedactor();
        capture.Add("  Passed Noisy.Test", LogSeverity.Info, redactor);
        capture.Add("  Failed to invoke hub method inside a passing test", LogSeverity.Info, redactor);
        capture.Add("  Failed Some.Namespace.Test(arg: True) [52 ms]", LogSeverity.Info, redactor);
        capture.Add("  Error Message:", LogSeverity.Info, redactor);
        capture.Add("   Expected: 1", LogSeverity.Info, redactor);
        capture.Add("   Actual: 2 with private-value", LogSeverity.Info, redactor);
        capture.Add("  Stack Trace:", LogSeverity.Info, redactor);
        capture.Add("     at Some.Namespace.Test() line 42", LogSeverity.Info, redactor);
        capture.Add("::add-mask::private-value", LogSeverity.Info, redactor);
        for (int i = 0; i < 13000; i++) capture.Add($"  Passed Some.Namespace.PassingTest{i}", LogSeverity.Info, redactor);
        capture.Add("Total tests: 13181", LogSeverity.Info, redactor);
        capture.Add("     Failed: 1", LogSeverity.Info, redactor);
        capture.Add("##[error]Process completed with exit code 1.", LogSeverity.Error, redactor);
        for (int i = 0; i < 300; i++) capture.Add($"checkout cleanup {i}", LogSeverity.Info, redactor);

        string excerpt = capture.Excerpt(redactor);
        Assert.Contains("  Failed Some.Namespace.Test(arg: True) [52 ms]", excerpt);
        Assert.Contains("  Error Message:\n   Expected: 1\n   Actual: 2 with ***\n  Stack Trace:", excerpt);
        Assert.Contains("at Some.Namespace.Test() line 42", excerpt);
        Assert.Contains("Total tests: 13181\n     Failed: 1\n##[error]Process completed with exit code 1.", excerpt);
        Assert.DoesNotContain("Failed to invoke hub method", excerpt);
        Assert.DoesNotContain("private-value", excerpt);
        Assert.DoesNotContain("cleanup", excerpt);
        Assert.True(excerpt.Split('\n').Length <= JobExecution.MaxExcerptLines);
        Assert.True(Encoding.UTF8.GetByteCount(excerpt) <= JobExecution.MaxExcerptBytes);
    }

    [Fact]
    public void Later_strong_failures_replace_weak_candidates_and_results_end_blocks()
    {
        var capture = new JobLogCapture();
        var redactor = new SecretRedactor();
        capture.Add("  Failed executing DbCommand (3ms) initial weak candidate", LogSeverity.Info, redactor);
        for (int i = 0; i < 300; i++)
        {
            capture.Add(i % 2 == 0 ? $"  Failed executing DbCommand (3ms) weak candidate {i}" : "  Failed executing DbCommand (3ms)", LogSeverity.Info, redactor);
            capture.Add($"  weak detail {i}", LogSeverity.Info, redactor);
        }
        capture.Add("  Failed Real.Test [52 ms]", LogSeverity.Info, redactor);
        capture.Add("  Error Message:", LogSeverity.Info, redactor);
        capture.Add("   Expected: true", LogSeverity.Info, redactor);
        capture.Add("  Passed Another.Test", LogSeverity.Info, redactor);
        capture.Add("  not part of the failure", LogSeverity.Info, redactor);
        capture.Add("  Failed Real.SecondTest", LogSeverity.Info, redactor);
        capture.Add("  Error Message:", LogSeverity.Info, redactor);
        capture.Add("   Actual: false", LogSeverity.Info, redactor);
        capture.Add("  Skipped Another.Skipped", LogSeverity.Info, redactor);
        capture.Add("  not part of the second failure", LogSeverity.Info, redactor);
        capture.Add("  Failed Real.ThirdTest (64ms)", LogSeverity.Info, redactor);
        capture.Add("   third failure detail", LogSeverity.Info, redactor);
        for (int i = 0; i < 13000; i++) capture.Add($"  Passed Some.Namespace.PassingTest{i}", LogSeverity.Info, redactor);
        capture.Add("##[error]Process completed with exit code 1.", LogSeverity.Error, redactor);
        for (int i = 0; i < 300; i++) capture.Add($"checkout cleanup {i}", LogSeverity.Info, redactor);

        string excerpt = capture.Excerpt(redactor);
        Assert.Contains("Failed Real.Test [52 ms]\n  Error Message:\n   Expected: true", excerpt);
        Assert.Contains("Failed Real.SecondTest\n  Error Message:\n   Actual: false", excerpt);
        Assert.Contains("Failed Real.ThirdTest (64ms)\n   third failure detail", excerpt);
        Assert.DoesNotContain("weak candidate", excerpt);
        Assert.DoesNotContain("not part of the failure", excerpt);
        Assert.DoesNotContain("not part of the second failure", excerpt);
        Assert.DoesNotContain("cleanup", excerpt);
        Assert.True(excerpt.Split('\n').Length <= JobExecution.MaxExcerptLines);
    }

    [Fact]
    public void Long_context_lines_do_not_push_out_the_test_failure_or_error()
    {
        var capture = new JobLogCapture();
        var redactor = new SecretRedactor();
        capture.Add("  Failed Real.Test [52 ms]", LogSeverity.Info, redactor);
        capture.Add("  Error Message:", LogSeverity.Info, redactor);
        capture.Add("   Failure detail must survive", LogSeverity.Info, redactor);
        for (int i = 0; i < 20; i++)
            capture.Add($"context {i} " + new string('界', 900) + $" end {i}", LogSeverity.Info, redactor);
        capture.Add("##[error]Process completed with exit code 1.", LogSeverity.Error, redactor);
        for (int i = 0; i < 300; i++) capture.Add($"checkout cleanup {i}", LogSeverity.Info, redactor);

        string excerpt = capture.Excerpt(redactor);
        string[] lines = excerpt.Split('\n');
        Assert.Contains("Failed Real.Test [52 ms]", excerpt);
        Assert.Contains("Error Message:\n   Failure detail must survive", excerpt);
        Assert.Equal("##[error]Process completed with exit code 1.", lines[^1]);
        Assert.Contains("end 19", excerpt);
        Assert.DoesNotContain("cleanup", excerpt);
        Assert.True(lines.Length <= JobExecution.MaxExcerptLines);
        Assert.True(Encoding.UTF8.GetByteCount(excerpt) <= JobExecution.MaxExcerptBytes);
        Assert.All(lines, line => Assert.True(Encoding.UTF8.GetByteCount(line) <= 400));
        Assert.Equal(excerpt, Encoding.UTF8.GetString(Encoding.UTF8.GetBytes(excerpt)));
    }

    [Fact]
    public void Failure_with_error_message_outlives_later_duration_only_candidates()
    {
        var capture = new JobLogCapture();
        var redactor = new SecretRedactor();
        capture.Add("  Failed Real.Test [52 ms]", LogSeverity.Info, redactor);
        capture.Add("  Error Message:", LogSeverity.Info, redactor);
        capture.Add("   real failure detail", LogSeverity.Info, redactor);
        for (int i = 0; i < 8; i++)
        {
            capture.Add($"  Failed request GET /endpoint{i} (3ms)", LogSeverity.Info, redactor);
            capture.Add($"   request detail {i}", LogSeverity.Info, redactor);
        }
        for (int i = 0; i < 300; i++) capture.Add($"checkout cleanup {i}", LogSeverity.Info, redactor);

        string excerpt = capture.Excerpt(redactor);
        Assert.Contains("Failed Real.Test [52 ms]\n  Error Message:\n   real failure detail", excerpt);
        Assert.DoesNotContain("request GET /endpoint0", excerpt);
        Assert.Contains("request GET /endpoint7", excerpt);
        Assert.True(excerpt.Split('\n').Length <= JobExecution.MaxExcerptLines);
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
