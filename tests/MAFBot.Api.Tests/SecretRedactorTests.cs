using System.Text.Json;
using MAFBot.Api.Plugins;

namespace MAFBot.Api.Tests;

public class SecretRedactorTests
{
    [Theory]
    [InlineData("curl -H 'Authorization: Bearer abc123' https://api.example.com",
        "curl -H 'Authorization: Bearer ***' https://api.example.com")]
    [InlineData("curl -H \"Authorization: Basic dXNlcjpwYXNz\" x", "curl -H \"Authorization: Basic ***\" x")]
    [InlineData("use Bearer eyJhbGciOi.payload.sig now", "use Bearer *** now")]
    [InlineData("gh auth login --with-token ghp_abcdefghijklmnopqrstuvwxyz0123456789",
        "gh auth login --with-token ghp_***")]
    [InlineData("export GH=github_pat_11ABCDEFG0123456789_abcdefghijklmnop", "export GH=github_pat_***")]
    [InlineData("oauth gho_abcdefghijklmnopqrstuvwxyz0123456789", "oauth gho_***")]
    [InlineData("key sk-ant-api03-abcdefghijklmnopqrstuv", "key sk-***")]
    [InlineData("slack xoxb-1234567890-abcdefghij", "slack xoxb-***")]
    [InlineData("Server=db;Database=app;User Id=sa;Password=S3cret!;Encrypt=true",
        "Server=db;Database=app;User Id=sa;Password=***;Encrypt=true")]
    [InlineData("Data Source=x;Pwd=hunter2", "Data Source=x;Pwd=***")]
    [InlineData("https://api.example.com/v1?api_key=abc123&page=2", "https://api.example.com/v1?api_key=***&page=2")]
    [InlineData("callback?access_token=tok123&x=1", "callback?access_token=***&x=1")]
    [InlineData("login password=hunter2 user=bob", "login password=*** user=bob")]
    [InlineData("secret: 'shh'", "secret: ***")]
    [InlineData("git clone https://alice:s3cr3t@github.com/acme/app.git",
        "git clone https://alice:***@github.com/acme/app.git")]
    public void Redact_ReplacesOnlyTheSecretPart(string input, string expected)
    {
        Assert.Equal(expected, SecretRedactor.Redact(input));
    }

    [Theory]
    [InlineData("git log --oneline -5")]
    [InlineData("Select-String -Path *.cs -Pattern TODO")]
    [InlineData("Read the password policy document")]
    [InlineData("tokens are counted per run")]
    [InlineData("https://github.com/acme/app/issues/12")]
    [InlineData("sk-learn is a library")]
    [InlineData("")]
    public void Redact_LeavesHarmlessTextUnchanged(string input)
    {
        Assert.Equal(input, SecretRedactor.Redact(input));
    }

    // The support bundle's doctor.json is serialized JSON, so redaction must not be applied to the
    // serialized text: rule 7 would swallow the quotes and emit invalid JSON ("name":***).
    [Fact]
    public void RedactJson_MasksSecretShapedValuesAndKeepsJsonValid()
    {
        var payload = new
        {
            checks = new[]
            {
                new { id = "llm:1", name = "LLM: sk-DoctorProbeSecret1234567", status = "ok", message = "reachable" },
            },
        };

        var json = SecretRedactor.RedactJson(payload);

        using var parsed = JsonDocument.Parse(json);
        var check = parsed.RootElement.GetProperty("checks")[0];
        Assert.Equal("LLM: sk-***", check.GetProperty("name").GetString());
        Assert.Equal("reachable", check.GetProperty("message").GetString());
    }

    [Fact]
    public void RedactJson_MasksValuesUnderSecretLookingKeys()
    {
        var json = SecretRedactor.RedactJson(new { password = "hunter2", note = "sk-abcdefghijklmnopqrstuv" });

        using var parsed = JsonDocument.Parse(json);
        Assert.Equal("***", parsed.RootElement.GetProperty("password").GetString());
        Assert.Equal("sk-***", parsed.RootElement.GetProperty("note").GetString());
    }

    // ---- #397: common credential shapes -------------------------------------------------------------------------

    [Theory]
    [InlineData("AWS_SECRET_ACCESS_KEY=wJalrXUtnFEMIK7MDENGbPxRfiCYFAKEFAKEKEY", "AWS_SECRET_ACCESS_KEY=***")]
    [InlineData("AWS_ACCESS_KEY_ID=AKIAIOSFODNN7FAKEKEY", "AWS_ACCESS_KEY_ID=AKIA***")]
    [InlineData("export AZURE_OPENAI_KEY=0123456789abcdef0123456789abcdef", "export AZURE_OPENAI_KEY=***")]
    [InlineData("SESSION_TOKEN: 'abc123def456'", "SESSION_TOKEN: ***")]
    [InlineData("jwt: eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiJmYWtlIn0.c2lnbmF0dXJlZmFrZQ", "jwt: eyJ***")]
    [InlineData("https://hooks.slack.com/services/T000/B000/FAKEFAKEFAKEFAKE", "https://hooks.slack.com/services/***")]
    [InlineData("https://contoso.webhook.office.com/webhookb2/abc-123@def/IncomingWebhook/xyz/456", "https://contoso.webhook.office.com/***")]
    [InlineData("https://discord.com/api/webhooks/1234567890/FakeToken_abc-def", "https://discord.com/api/webhooks/***")]
    [InlineData("{\"apiKey\": \"fake-json-key-123456\"}", "{\"apiKey\": \"***\"}")]
    [InlineData("{ \"client_secret\":\"s3cr3t-value\", \"name\": \"x\" }", "{ \"client_secret\":\"***\", \"name\": \"x\" }")]
    public void CommonCredentialShapesAreMasked(string input, string expected) =>
        Assert.Equal(expected, SecretRedactor.Redact(input));

    [Fact]
    public void PrivateKeyBlocksAreMaskedBetweenTheirMarkers()
    {
        var input = "before\n-----BEGIN OPENSSH PRIVATE KEY-----\nb3BlbnNzaC1rZXktdjEAAAAAFAKEFAKE\nZmFrZWZha2U=\n-----END OPENSSH PRIVATE KEY-----\nafter";

        var output = SecretRedactor.Redact(input);

        Assert.DoesNotContain("b3BlbnNzaC1rZXk", output, StringComparison.Ordinal);
        Assert.DoesNotContain("ZmFrZWZha2U", output, StringComparison.Ordinal);
        Assert.Contains("-----BEGIN OPENSSH PRIVATE KEY-----", output, StringComparison.Ordinal);
        Assert.Contains("-----END OPENSSH PRIVATE KEY-----", output, StringComparison.Ordinal);
        Assert.StartsWith("before\n", output, StringComparison.Ordinal);
        Assert.EndsWith("\nafter", output, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("the token limit is reached after 8000 tokens")]
    [InlineData("MaxTokens: 1000")]
    [InlineData("var apiKeyField = document.getElementById('x');")]
    [InlineData("PRIMARY_KEYBOARD=us")]
    [InlineData("see AKIA documentation for the key id format")]
    [InlineData("{\"name\": \"asterly\", \"keywords\": [\"a\"]}")]
    [InlineData("a.b.c and eyJ alone are just text")]
    [InlineData("https://hooks.example.com/services/docs")]
    public void ProseAndIdentifiersAreLeftAlone(string input) =>
        Assert.Equal(input, SecretRedactor.Redact(input));
}
