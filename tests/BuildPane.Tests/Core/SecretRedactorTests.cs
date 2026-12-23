using BuildPane.Core.Redaction;
using BuildPane.Core.Logging;
using BuildPane.Core.Models;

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
    [InlineData("password=\"abc def", "password=\"***")]
    [InlineData("password='abc def", "password='***")]
    [InlineData("password: ab,cd", "password: ***")]
    [InlineData("password=abc, next=value", "password=***, next=value")]
    [InlineData("password=abc,token=SECRET1", "password=***,token=***")]
    [InlineData("password=abc,def,token=SECRET1,secret=SECRET2", "password=***,token=***,secret=***")]
    [InlineData("authorization: token SECRET1,token=SECRET2", "authorization: token ***,token=***")]
    [InlineData("--token abc --password def", "--token *** --password ***")]
    [InlineData("https://user:p@ss@host", "https://***@host")]
    [InlineData("{\\\"password\\\":\\\"x\\\"}", "{\\\"password\\\":\\\"***\\\"}")]
    [InlineData("{\\\"password\\\":\\\"abc def\\\"}", "{\\\"password\\\":\\\"***\\\"}")]
    [InlineData("ghs_1234567890123.abcSECRET.signature-123", "***")]
    [InlineData("ghs_123.abcSECRET.signature-", "***")]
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
    public void Evicts_oldest_registered_secrets_and_masks_the_newest()
    {
        var redactor = new SecretRedactor(2);
        redactor.AddSecret("first-secret");
        redactor.AddSecret("first-secret");
        redactor.AddSecret("second-secret");
        redactor.AddSecret("third-secret");
        Assert.Equal("first-secret *** ***", redactor.Redact("first-secret second-secret third-secret"));
        redactor.AddSecret("fourth-secret");
        Assert.Equal("second-secret *** ***", redactor.Redact("second-secret third-secret fourth-secret"));
    }

    [Fact]
    public void Job_masks_are_bounded_without_evicting_registered_values()
    {
        var redactor = new SecretRedactor(2);
        redactor.AddSecret("registered-first");
        redactor.AddSecret("registered-second");
        for (int i = 0; i < 10; i++)
            Assert.Equal("::add-mask::***", redactor.Redact($"::add-mask::job-value-{i}"));
        Assert.Equal("*** *** *** *** job-value-7", redactor.Redact("registered-first registered-second job-value-8 job-value-9 job-value-7"));
        redactor.AddSecret("registered-third");
        Assert.Equal("registered-first *** *** ***", redactor.Redact("registered-first registered-second registered-third job-value-9"));
    }

    [Fact]
    public async Task LogHub_publishing_continues_past_default_cap_and_registration_is_independent()
    {
        var redactor = new SecretRedactor();
        var hub = new LogHub(redactor, TimeProvider.System, 2);
        redactor.AddSecret("registered-before");
        for (int i = 0; i < 4098; i++)
            hub.Publish(null, LogSource.Stdout, LogSeverity.Info, $"::add-mask::job-value-{i}");
        hub.Publish(null, LogSource.Stdout, LogSeverity.Info, "job-value-4097 registered-before");
        redactor.AddSecret("registered-after");
        Assert.Equal("*** ***", redactor.Redact("registered-before registered-after"));
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cancellation.CancelAfter(TimeSpan.FromSeconds(5));
        await using var entries = hub.SubscribeAsync(cancellation.Token).GetAsyncEnumerator(cancellation.Token);
        Assert.True(await entries.MoveNextAsync());
        Assert.Equal("::add-mask::***", entries.Current.Text);
        Assert.True(await entries.MoveNextAsync());
        Assert.Equal("*** ***", entries.Current.Text);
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
