using BuildPane.Core.Redaction;

namespace BuildPane.Tests.Core;

public sealed class SecretRedactorTests
{
    [Theory]
    [InlineData("Authorization: Bearer abc.def-SECRET", "Authorization: Bearer ***")]
    [InlineData("Authorization: Basic abc-SECRET", "Authorization: Basic ***")]
    [InlineData("authorization=token abc-SECRET", "authorization=token ***")]
    [InlineData("{\"password\": \"x\"}", "{\"password\": \"***\"}")]
    [InlineData("{\"access_token\":\"x\"}", "{\"access_token\":\"***\"}")]
    [InlineData("ACCESS_KEY=x", "ACCESS_KEY=***")]
    [InlineData("AccountKey=x", "AccountKey=***")]
    [InlineData("private_key=x", "private_key=***")]
    [InlineData("shared-key=x", "shared-key=***")]
    [InlineData("https://user:pass@host", "https://***@host")]
    [InlineData("https://user@host", "https://***@host")]
    [InlineData("password=\"ab\\\"SECRET\"", "password=\"***\"")]
    public void Redacts_complete_credentials_and_is_idempotent(string text, string expected)
    {
        var redactor = new SecretRedactor();
        Assert.Equal(expected, redactor.Redact(text));
        Assert.Equal(expected, redactor.Redact(expected));
    }

    [Fact]
    public void Finds_github_tokens_after_literal_json_newlines()
    {
        string token = "ghp_" + "1234567890abcdef";
        var redactor = new SecretRedactor();
        Assert.Equal(@"msg\n***", redactor.Redact(@"msg\n" + token));
    }

    [Fact]
    public void Registers_every_mask_decodes_values_and_registers_multiline_parts()
    {
        var redactor = new SecretRedactor();
        string input = "::add-mask::pa%25ss-SECRET\n::add-mask::first-line%0Asecond-line%0Dthird-line\n::add-mask::last-SECRET";
        string clean = redactor.Redact(input);
        Assert.Equal("::add-mask::***\n::add-mask::***\n::add-mask::***", clean);
        Assert.Equal("*** *** *** ***", redactor.Redact("pa%ss-SECRET first-line second-line third-line"));
        Assert.Equal("***", redactor.Redact("last-SECRET"));
        redactor.AddSecret("four\nfive");
        Assert.Equal("***", redactor.Redact("four\nfive"));
        Assert.Equal("*** ***", redactor.Redact("four five"));
    }

    [Fact]
    public void Enforces_a_cap_without_silently_unmasking_existing_values()
    {
        var redactor = new SecretRedactor(2);
        redactor.AddSecret("first-secret");
        redactor.AddSecret("first-secret");
        redactor.AddSecret("second-secret");
        Assert.Throws<InvalidOperationException>(() => redactor.AddSecret("third-secret"));
        Assert.Equal("*** ***", redactor.Redact("first-secret second-secret"));
    }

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
