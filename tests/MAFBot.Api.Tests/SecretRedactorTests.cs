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
}
