using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Asterly.Desktop;

namespace Asterly.Desktop.Tests;

public sealed class UpdateVerifierTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("mafbot-update-tests-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Fact]
    public void FindChecksum_ReadsSha256SumFormat()
    {
        var hash = new string('a', 64);
        var sums = $"{new string('b', 64)}  Asterly-win-x64.zip\r\n{hash.ToUpperInvariant()} *MAFBot-Setup.exe\n";

        Assert.Equal(hash, UpdateVerifier.FindChecksum(sums, "MAFBot-Setup.exe"));
        Assert.Null(UpdateVerifier.FindChecksum(sums, "Other.exe"));
        Assert.Null(UpdateVerifier.FindChecksum("not-a-hash  MAFBot-Setup.exe", "MAFBot-Setup.exe"));
    }

    [Fact]
    public void Verify_AcceptsMatchingChecksum_WhenNoSignerIsPinned()
    {
        var file = WriteUnsignedExe();

        UpdateVerifier.Verify(file, Sha256(file), expectedSignerSubject: null);
    }

    [Fact]
    public void Verify_RefusesMissingOrMismatchedChecksum()
    {
        var file = WriteUnsignedExe();

        Assert.Throws<InvalidOperationException>(() => UpdateVerifier.Verify(file, null, null));
        Assert.Throws<InvalidOperationException>(() => UpdateVerifier.Verify(file, new string('0', 64), null));
    }

    [Fact]
    public void Verify_RefusesUnsignedInstaller_WhenSignerIsPinned()
    {
        var file = WriteUnsignedExe();

        var ex = Assert.Throws<InvalidOperationException>(() => UpdateVerifier.Verify(file, Sha256(file), "CN=Asterly"));
        Assert.Contains("Authenticode", ex.Message);
    }

    [Fact]
    public void Verify_ChecksPinnedSignerOfValidlySignedFile()
    {
        // The runtime's own assemblies carry an embedded Microsoft Authenticode signature.
        var signed = typeof(object).Assembly.Location;
#pragma warning disable SYSLIB0057
        using var cert = new X509Certificate2(X509Certificate.CreateFromSignedFile(signed));
#pragma warning restore SYSLIB0057

        UpdateVerifier.Verify(signed, Sha256(signed), cert.Subject);
        var ex = Assert.Throws<InvalidOperationException>(() => UpdateVerifier.Verify(signed, Sha256(signed), "CN=Asterly"));
        Assert.Contains("expected publisher", ex.Message);
    }

    private string WriteUnsignedExe()
    {
        var path = Path.Combine(_dir, "MAFBot-Setup.exe");
        File.WriteAllBytes(path, [0x4D, 0x5A, 1, 2, 3, 4]);
        return path;
    }

    private static string Sha256(string path) => Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)));
}
