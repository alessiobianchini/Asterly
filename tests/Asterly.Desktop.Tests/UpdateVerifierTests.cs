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
        var sums = $"{new string('b', 64)}  Asterly-win-x64.zip\r\n{hash.ToUpperInvariant()} *Asterly-Setup.exe\n";

        Assert.Equal(hash, UpdateVerifier.FindChecksum(sums, "Asterly-Setup.exe"));
        Assert.Null(UpdateVerifier.FindChecksum(sums, "Other.exe"));
        Assert.Null(UpdateVerifier.FindChecksum("not-a-hash  Asterly-Setup.exe", "Asterly-Setup.exe"));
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
        var ex = Assert.Throws<InvalidOperationException>(() => UpdateVerifier.Verify(signed, Sha256(signed), cert.Subject));
        Assert.Contains("public key", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void IsSignerPublicKeyPinned_AcceptsTheReleaseKeyAndRejectsDifferentKeyWithSameSubject()
    {
        using var releaseSigner = LoadReleaseSigner();
        using var forgedKey = RSA.Create(2048);
        var request = new CertificateRequest(
            releaseSigner.SubjectName,
            forgedKey,
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);
        using var forgedSigner = request.CreateSelfSigned(
            new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero),
            new DateTimeOffset(2040, 1, 1, 0, 0, 0, TimeSpan.Zero));

        Assert.Equal(releaseSigner.Subject, forgedSigner.Subject);
        Assert.True(UpdateVerifier.IsSignerPublicKeyPinned(releaseSigner));
        Assert.False(UpdateVerifier.IsSignerPublicKeyPinned(forgedSigner));
    }

    [Fact]
    public void IsSignerPublicKeyPinned_AcceptsBothKeysDuringRotation()
    {
        using var releaseSigner = LoadReleaseSigner();
        using var nextKey = RSA.Create(2048);
        var request = new CertificateRequest(
            releaseSigner.SubjectName,
            nextKey,
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);
        using var nextSigner = request.CreateSelfSigned(
            new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero),
            new DateTimeOffset(2040, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var nextKeyHash = Convert.ToHexString(SHA256.HashData(nextSigner.PublicKey.ExportSubjectPublicKeyInfo()));
        var rotationPins = new[]
        {
            "D35CD8F03D6C7D6EFC42DE6AC3D5233760B936A9A326AC3223EF811AF69B01B6",
            nextKeyHash,
        };

        Assert.True(UpdateVerifier.HasPinnedSignerPublicKey(releaseSigner, rotationPins));
        Assert.True(UpdateVerifier.HasPinnedSignerPublicKey(nextSigner, rotationPins));
    }

    private string WriteUnsignedExe()
    {
        var path = Path.Combine(_dir, "Asterly-Setup.exe");
        File.WriteAllBytes(path, [0x4D, 0x5A, 1, 2, 3, 4]);
        return path;
    }

    private static string Sha256(string path) => Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)));

    private static X509Certificate2 LoadReleaseSigner()
    {
        var certificateBytes = Convert.FromBase64String(string.Concat(
            ReleaseSignerCertificatePem
                .Split('\n')
                .Where(line => !line.StartsWith("-----", StringComparison.Ordinal))));
        return X509CertificateLoader.LoadCertificate(certificateBytes);
    }

    private const string ReleaseSignerCertificatePem = """
        -----BEGIN CERTIFICATE-----
        MIIEIDCCAoigAwIBAgIQWcr5drDBBY5Dgj6W80oNszANBgkqhkiG9w0BAQsFADAo
        MSYwJAYDVQQDDB1Bc3Rlcmx5IFJlbGVhc2UgKHNlbGYtc2lnbmVkKTAeFw0yNjEy
        MDYxMjAyMDNaFw0zMTEyMDYxMjEyMDNaMCgxJjAkBgNVBAMMHUFzdGVybHkgUmVs
        ZWFzZSAoc2VsZi1zaWduZWQpMIIBojANBgkqhkiG9w0BAQEFAAOCAY8AMIIBigKC
        AYEA0m45xKbGPKJgB+9CnI2PnKhiLgqD9p0GH+LjWiJx6+Ph7HKM3AL5q/h+f7+z
        DESAzqdKMRGYYmsKtQV6+t/qWEteXSSyXqJ4FhS1JjBXVIHAyZ4l1XB0zneqfIW3
        AiVUjGyvl5z50IjbVFUtHFbd+LqjKGTtp5Sz0w9Y51j99i57BmeYc95oSGrgaZZI
        x9h0ZfI3cQYqPbNZ9NTb1Bgncg2U/cjjm9e1Ykcxno7tWVU5mcxtHg7Ikw0k0qUf
        n4TohGJ1p5lJe7LvZkCGp5ExphnYAP3IO0ESdMS4PVEbVZ8QRjlysL3yHemBlRdC
        NGY/cvWsDcmwNmoItR5BMWcv4HdmqGihZ0bU7n+bvUNbj8g9YjaHAAvpA0v+A+k3
        Q4c/6wvAneATVKvF87kfW2C02TEWKpcabpIXVlBB0Kf3dC0ZgnAPvAKsSMZom/Pg
        BhaVtRfqpFrQC2fmKtiHRyW3+Y1dJMxt+0sWBDnJYFdYjswFUJIU9uuRFJ8gViQk
        gDWRAgMBAAGjRjBEMA4GA1UdDwEB/wQEAwIHgDATBgNVHSUEDDAKBggrBgEFBQcD
        AzAdBgNVHQ4EFgQUHtMpc5CX3vX0rjIOoYbWQbRxBtIwDQYJKoZIhvcNAQELBQAD
        ggGBAADY47zYnmxYv3BMuVsZ/+WBujEVaHBVJkHzqAwwfyRjqTSxshe6/gEnkeQq
        H6NfpP4PeJHG3YxB1KiY3SyrDcrHqxh/uEzsoSzxB9cZ3uksoY1uWNRGJayfaUBi
        y7113/7aYDhxXS6QseO1MLehCWr/dVAE59QHi3o5VADQkLbHnU2P0BU+vYr0CCGY
        NpDU2cFbTih9BjCLG3oyGnopOFHWU8oJdGPDZHj9MNKeYSQCO3xukQPHNWZj+8ux
        Z3h3cHzJTxVaEFwYWsvPVBiV1FOu2xnv481YyQ7j3d4axzdr8Iigezxq1ws2NHJE
        A4yWUBy7erfcVHPwyOb/sjCIcBZclU/3pZigL3unLZJok8l8pG47NWHQ/5Ox2fdb
        UVuXmsQNmHPweEd8eGF7LYAh5nKAJ0EEuUc6kDtYSGbSPORZ67vvskyYZ2ZKOpNL
        AYJC9gxwePQ+fCtsYFcCWlPxBmuKzLuhPgIZB6I2X9LZgbsA8lT6qSwrK2YcGlNq
        KiesZg==
        -----END CERTIFICATE-----
        """;
}
