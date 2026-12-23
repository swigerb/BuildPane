using BuildPane.Core.Redaction;

namespace BuildPane.Tests.Core;

public sealed class SecretRedactorTests
{
    [Fact]
    public void Known_and_pattern_secrets_are_masked_idempotently()
    {
        var redactor = new SecretRedactor();
        Assert.Equal("::add-mask::***", redactor.Redact("::add-mask::my-secret-value"));
        string text = "ghp_1234567890abcdef password=hello Bearer abc.def-123 my-secret-value";
        string clean = redactor.Redact(text);
        Assert.DoesNotContain("ghp_", clean);
        Assert.DoesNotContain("hello", clean);
        Assert.DoesNotContain("abc.def", clean);
        Assert.DoesNotContain("my-secret-value", clean);
        Assert.Equal(clean, redactor.Redact(clean));
    }
}
