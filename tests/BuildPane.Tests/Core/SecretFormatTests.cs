using System.Text;
using BuildPane.Core.Logging;
using BuildPane.Core.Models;
using BuildPane.Core.Redaction;

namespace BuildPane.Tests.Core;

public sealed class SecretFormatTests
{
    private const string Letters = "aB3dE6gH9jK2mN5pQ8sT1vW4yZ7bC0fR3hJ6kL9nP2rS5tU8wX1zA4cD7eF0gH3j";
    private const string Upper = "AB3DE6GH9JK2MN5PQ8ST1VW4YZ7";

    // Put together here, so that the repository holds nothing that looks like a real secret.
    public static TheoryData<string, string> Secrets()
    {
        string jwt = "eyJ" + Letters[..20] + ".eyJ" + Letters[..30] + "." + Letters[..43];
        TheoryData<string, string> data = [];
        foreach (string value in new[]
        {
            "AK" + "IA" + Upper[..16], "AS" + "IA" + Upper[..16], "np" + "m_" + Letters[..36], "oy" + "2" + Letters[..43].ToLowerInvariant(),
            "xo" + "xb-123456789012-" + Letters[..24], "xa" + "pp-1-" + Letters[..24], "sk-" + "ant-api03-" + Letters + "-_AA",
            "sk-" + "proj-" + Letters[..40], "sk-" + Letters[..48], "AI" + "za" + Letters[..35], "ya" + "29." + Letters[..40],
            "sk" + "_live_" + Letters[..24], "rk" + "_test_" + Letters[..24], "wh" + "sec_" + Letters[..32], "gl" + "pat-" + Letters[..20], "hf" + "_" + Letters[..34], jwt,
        }) data.Add(value, "***");
        data.Add("https://a.blob.core.windows.net/c?sv=2024&sig=" + Letters[..40] + "%3D&se=2027", "https://a.blob.core.windows.net/c?sv=2024&sig=***&se=2027");
        data.Add("https://hooks.slack.com/services/T0000/B0000/" + Letters[..24], "https://hooks.slack.com/services/***");
        return data;
    }

    [Theory]
    [MemberData(nameof(Secrets))]
    public void Masks_known_formats_wherever_they_stand(string secret, string masked)
    {
        var redactor = new SecretRedactor();
        foreach (string pattern in new[] { "{0}", "using {0} now", "[\"{0}\"]", "a={0}", "({0})", "end {0}", "{\"text\":\"one\\n{0}\"}", "\\u0022{0}\\u0022" })
        {
            string clean = redactor.Redact(pattern.Replace("{0}", secret, StringComparison.Ordinal));
            Assert.Equal(pattern.Replace("{0}", masked, StringComparison.Ordinal), clean);
            Assert.Equal(clean, redactor.Redact(clean));
        }
    }

    [Theory]
    [InlineData("HEAD is now at 9f86d081884c7d659a2feaa0c55ad015a3bf4f1b")]
    [InlineData("sha256:9f86d081884c7d659a2feaa0c55ad015a3bf4f1b2b0b822cd15d6c15b0f00a08")]
    [InlineData("integrity sha512-aB3dE6gH9jK2mN5pQ8sT1vW4yZ7bC0fR3hJ6kL9nP2rS5tU8wX1zA4cD7eF0gH3jaB3dE6gH9jK2mN5pQ8sT1w==")]
    [InlineData("0f8fad5b-d9cb-469f-a165-70867728950e")]
    [InlineData("Restored task-9f86d081884c7d659a2feaa0c55ad015a3bf4f1b2b0b822cd15d6c15b0f00a08 and npm_config_cache")]
    [InlineData("Microsoft.NETCore.App.Runtime.linux-x64 11.0.1 -> bin/Release/net11.0/risk-assessment.dll")]
    [InlineData("-----BEGIN CERTIFICATE-----")]
    [InlineData("design=abcdefghijklmnopqrstuvwxyz sk-learn eyJhbGciOi AKIA")]
    public void Leaves_ordinary_output_alone(string text) => Assert.Equal(text, new SecretRedactor().Redact(text));

    [Theory]
    [InlineData("", "\n")]
    [InlineData("RSA ", "\r\n")]
    [InlineData("OPENSSH ", "\\n")]
    [InlineData("PGP ", "\n")]
    public void Masks_a_private_key_in_one_text(string kind, string line)
    {
        string text = $"before{line}{Key(kind, line)}{line}after";
        Assert.Equal($"before{line}***{line}after", new SecretRedactor().Redact(text));
    }

    [Fact]
    public async Task Masks_a_private_key_that_arrives_line_by_line()
    {
        var hub = new LogHub(new SecretRedactor(), TimeProvider.System);
        string[] lines = Key("RSA ", "\n").Split('\n');
        foreach (string line in lines)
        {
            hub.Publish("r", LogSource.Step, LogSeverity.Info, "  " + line);
            hub.Publish("r", LogSource.Stdout, LogSeverity.Info, "other");
        }
        hub.Publish("r", LogSource.Step, LogSeverity.Info, "Done");
        List<string> seen = [];
        await foreach (LogEntry entry in hub.SubscribeAsync(TestContext.Current.CancellationToken))
        {
            seen.Add(entry.Text);
            if (entry.Text == "Done") break;
        }
        Assert.Equal(lines.Length, seen.Count(text => text == "other"));
        Assert.All(seen.Where(text => text is not ("other" or "Done")), text => Assert.Equal("***", text.Trim()));
    }

    [Theory]
    [InlineData("{0}")]
    [InlineData("web-1  | {0}")]
    [InlineData("     12\t{0}")]
    [InlineData("# {0}")]
    [InlineData("\"{0}\\n\" +")]
    [InlineData("\"{0}\\r\\n\" +")]
    [InlineData("12:{0}")]
    [InlineData("2026-12-29T10:00:00.0000000Z {0}")]
    public void Masks_the_lines_of_a_private_key_whatever_stands_around_them(string pattern)
    {
        var key = new PrivateKeyLines();
        var redactor = new SecretRedactor();
        foreach ((string kind, string tail) in new[] { ("RSA ", "Qm9vaw=="), ("PGP ", "=Qm9v"), ("", "Qm9v") })
        {
            string all = string.Join('\n', Key(kind, "\n", tail).Split('\n').Select(line => redactor.Redact(key.Mask(pattern.Replace("{0}", line, StringComparison.Ordinal)))));
            Assert.DoesNotContain("PRIVATE KEY", all, StringComparison.Ordinal);
            Assert.DoesNotContain(Letters[..10], all, StringComparison.Ordinal);
            Assert.DoesNotContain("Qm9v", all, StringComparison.Ordinal);
        }
        Assert.Equal("done", key.Mask("done"));
    }

    [Theory]
    [InlineData(@"\n", @"\u002B")]
    [InlineData(@"\n", @"\/")]
    [InlineData(@"\\n", @"\\u002b")]
    public void Masks_a_private_key_in_json(string line, string escaped)
    {
        string body = string.Join(line, Enumerable.Repeat(Letters[..30] + escaped + Letters[..30], 4));
        foreach (string end in new[] { line + "-----END PRIVATE KEY-----", "" })
            Assert.Equal("{\"pem\":\"***\"}", new SecretRedactor().Redact("{\"pem\":\"-----BEGIN PRIVATE KEY-----" + line + body + end + "\"}"));
    }

    [Theory]
    [InlineData(@"{\u0022url\u0022:\u0022https://x.blob/a?sv=1\u0026sig=SECRET\u0022, \u0022next\u0022:1}")]
    [InlineData(@"{\u0022Authorization\u0022:\u0022Bearer SECRET\u0022, \u0022next\u0022:1}")]
    [InlineData(@"{\u0022api_key\u0022:\u0022SECRET with space SECRET\u0022, \u0022next\u0022:1}")]
    [InlineData(@"{\u0022redis_secret\u0022:\u0022host:6380,password=SECRET,ssl=True\u0022, \u0022next\u0022:1}")]
    [InlineData(@"{\u0022password\u0022:\u0022SECRET\\\\\u0022, \u0022next\u0022:1}")]
    [InlineData(@"{\\u0022password\\u0022:\\u0022SECRET\\u0022, \u0022next\u0022:1}")]
    [InlineData(@"{\u0022Authorization\u0022:\u0022Digest username=x,response=SECRET\u0022, \u0022next\u0022:1}")]
    [InlineData(@"\u0022Bearer ab\u002BSECRET\u0022, \u0022next\u0022:1")]
    [InlineData(@"one\nBearer SECRET\u0022, \u0022next\u0022:1")]
    [InlineData(@"send \u0022Bearer SECRET\u0022, \u0022next\u0022:1")]
    public void Masks_secrets_in_json_with_escaped_quotes(string pattern)
    {
        string text = new SecretRedactor().Redact(pattern.Replace("SECRET", Letters[..24], StringComparison.Ordinal));
        Assert.DoesNotContain(Letters[..24], text, StringComparison.Ordinal);
        Assert.Contains(@"\u0022next\u0022:1", text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(@"{\u0022password\u0022:\u0022ab\\\u0022SECRET\u0022}")]
    [InlineData(@"{\u0022password\u0022:\u0022ab\\u0022SECRET\u0022}")]
    [InlineData(@"run SecretsDir=\u0022C:\\certs\\\u0022 password=\u0022SECRET\u0022 x")]
    [InlineData(@"{\\\u0022password\\\u0022:\\\u0022ab\\\\\\\\\\\u0022,\\\u0022token\\\u0022:\\\u0022SECRET\\\u0022}")]
    [InlineData(@"$passwords = \u0022a\u0022,\u0022SECRET\u0022 x")]
    [InlineData(@"token: \u0022a\u0022,SECRET")]
    [InlineData(@"password=\U0022SECRET\U0022 x")]
    [InlineData(@"{""log"":""failed\nBearer token: SECRET\n""}")]
    [InlineData(@"x\nBearer password=SECRET")]
    [InlineData(@"{""request"":""GET / HTTP/1.1\r\nAuthorization: Basic abc123==\r\nX-Api-Key: SECRET\r\n""}")]
    [InlineData(@"{""request"":""x\nAuthorization: Bearer abc\nProxy-Authorization: Basic SECRET\n""}")]
    [InlineData(@"{""log"":""Bearer token: abc\npassword: SECRET\n""}")]
    [InlineData(@"x\nBearer Bearer SECRET")]
    [InlineData(@"x\nBearer token==SECRET")]
    [InlineData(@"{""log"":""API_TOKEN=abc\n{\""Authorization\"":\""Bearer ***\"",\""Accept\"":\""json\""}\npassword: SECRET\n""}")]
    [InlineData(@"token: abc\r\n{\""password\"":\""two words\"",\""n\"":1}\r\nX-Api-Key: SECRET")]
    [InlineData(@"{\""Authorization\"":\""Bearer ***\"",\""n\"":1}\npassword: SECRET")]
    [InlineData(@"x\nAuthorization: token : SECRET")]
    [InlineData(@"x\nAuthorization: {token: SECRET")]
    [InlineData(@"Bearer token: token: SECRET")]
    [InlineData(@"x\nBearer x--token SECRET")]
    [InlineData(@"Bearer https://SECRET@host")]
    [InlineData(@"Bearer token: x\u0022Bearer SECRET")]
    [InlineData(@"x\nBearer --token SECRET")]
    [InlineData(@"x\nauthorization: token: SECRET")]
    [InlineData(@"Bearer ab\/password=SECRET")]
    [InlineData(@"Bearer token \u0022password\u0022: \u0022a SECRET\u0022")]
    public void Masks_the_rest_when_the_end_of_an_escaped_value_is_not_clear(string pattern) =>
        Assert.DoesNotContain(Letters[..24], new SecretRedactor().Redact(pattern.Replace("SECRET", Letters[..24], StringComparison.Ordinal)), StringComparison.Ordinal);

    [Theory]
    [InlineData(@"\u0022password\u0022:\u0022x\u0022, ")]
    [InlineData(@"password=\u0022ab\\\u0022")]
    [InlineData(@"password=\u0022ab\u0022,")]
    [InlineData("Bearer a ")]
    [InlineData("access_token=abcdef&x=1&")]
    [InlineData("password=")]
    [InlineData("password=,")]
    [InlineData("password=a,b")]
    [InlineData(@"Authorization:")]
    [InlineData(@"password=\""")]
    [InlineData(@"\nSERVICE_PASSWORD=\""a b\""")]
    [InlineData("authorization: token: \\u0022a\\u0022 ")]
    public void Long_lines_take_linear_time(string part)
    {
        // Compared with a shorter line, because a busy build machine can be 30 times slower than another.
        const int Times = 8;
        string line = string.Concat(Enumerable.Repeat(part, 125_000 / part.Length)), longer = string.Concat(Enumerable.Repeat(line, Times));
        Time(line);
        double ratio = double.MaxValue;
        // Quadratic time would be 64 times as long.
        for (int attempt = 0; attempt < 5 && ratio >= Times * 4; attempt++) ratio = Math.Min(ratio, Time(longer) / Math.Max(1, Time(line)));
        Assert.InRange(ratio, 0, Times * 4);

        static double Time(string text)
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            new SecretRedactor().Redact(text);
            return watch.Elapsed.TotalMilliseconds;
        }
    }

    [Fact]
    public void A_header_without_a_key_does_not_hide_the_output_after_it()
    {
        var key = new PrivateKeyLines();
        key.Mask("-----BEGIN PRIVATE KEY-----");
        for (int line = 0; line < 6; line++) key.Mask("expected a key: " + line);
        Assert.Equal("Done", key.Mask("Done"));
    }

    private static string Key(string kind, string line, string tail = "Qm9vaw==")
    {
        string block = kind == "PGP " ? " BLOCK" : "";
        var text = new StringBuilder("-----BEGIN " + kind + "PRIVATE KEY" + block + "-----" + line);
        for (int index = 0; index < 5; index++) text.Append(Letters).Append(line);
        return text.Append(tail).Append(line).Append("-----END " + kind + "PRIVATE KEY" + block + "-----").ToString();
    }
}
