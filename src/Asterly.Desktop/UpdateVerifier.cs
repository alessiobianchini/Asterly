using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Asterly.Desktop;

/// <summary>
/// Checks a downloaded installer before it is run: its SHA-256 must match the release's SHA256SUMS asset and,
/// when this build pins a signer (signed release builds), its signer must match the pinned public key and subject.
/// Every failure throws, so nothing is run unless all checks pass.
/// </summary>
internal static class UpdateVerifier
{
    public const string ChecksumsAssetName = "SHA256SUMS";
    private static readonly string[] PinnedSignerPublicKeySha256 =
    [
        // Ship both pins with the current signer before rotating the release certificate.
        "D35CD8F03D6C7D6EFC42DE6AC3D5233760B936A9A326AC3223EF811AF69B01B6",
    ];

    internal static bool IsSignerPublicKeyPinned(X509Certificate2 signer) =>
        HasPinnedSignerPublicKey(signer, PinnedSignerPublicKeySha256);

    internal static bool HasPinnedSignerPublicKey(X509Certificate2 signer, IEnumerable<string> pinnedSpkiSha256)
    {
        var actual = Convert.ToHexString(SHA256.HashData(signer.PublicKey.ExportSubjectPublicKeyInfo()));
        return pinnedSpkiSha256.Contains(actual, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Certificate subject pinned at build time from the release signing certificate; null for unsigned builds.</summary>
    public static string? PinnedSignerSubject { get; } = typeof(UpdateVerifier).Assembly
        .GetCustomAttributes<AssemblyMetadataAttribute>()
        .FirstOrDefault(a => a.Key == "UpdateSignerSubject")?.Value is { Length: > 0 } subject ? subject : null;

    /// <summary>Returns the lowercase hex SHA-256 listed for <paramref name="fileName"/> in sha256sum format, or null.</summary>
    public static string? FindChecksum(string checksums, string fileName)
    {
        foreach (var rawLine in checksums.Split('\n'))
        {
            var parts = rawLine.Trim().Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 2 &&
                parts[0].Length == 64 &&
                parts[0].All(Uri.IsHexDigit) &&
                string.Equals(parts[1].TrimStart('*'), fileName, StringComparison.OrdinalIgnoreCase))
            {
                return parts[0].ToLowerInvariant();
            }
        }

        return null;
    }

    public static void Verify(string filePath, string? expectedSha256, string? expectedSignerSubject)
    {
        if (string.IsNullOrWhiteSpace(expectedSha256))
        {
            throw new InvalidOperationException("The release does not publish a SHA-256 checksum for the installer.");
        }

        string actual;
        using (var stream = File.OpenRead(filePath))
        {
            actual = Convert.ToHexStringLower(SHA256.HashData(stream));
        }

        if (!string.Equals(actual, expectedSha256.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("The downloaded installer does not match the published SHA-256 checksum.");
        }

        if (expectedSignerSubject is null)
        {
            return;
        }

        if (!HasValidAuthenticodeSignature(filePath))
        {
            throw new InvalidOperationException("The downloaded installer has no valid Authenticode signature.");
        }

        bool publicKeyPinned;
        string? subject;
        try
        {
#pragma warning disable SYSLIB0057 // Reads the signer of a file whose signature WinVerifyTrust has just validated.
            using var signer = new X509Certificate2(X509Certificate.CreateFromSignedFile(filePath));
#pragma warning restore SYSLIB0057
            publicKeyPinned = IsSignerPublicKeyPinned(signer);
            subject = signer.Subject;
        }
        catch (CryptographicException)
        {
            throw new InvalidOperationException("The downloaded installer signer certificate could not be read.");
        }

        if (!publicKeyPinned)
        {
            throw new InvalidOperationException("The downloaded installer is signed by an unpinned public key.");
        }

        if (!string.Equals(subject, expectedSignerSubject, StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"The downloaded installer is signed by '{subject}', not by the expected publisher.");
        }
    }

    private static bool HasValidAuthenticodeSignature(string filePath)
    {
        var fileInfo = new WinTrustFileInfo { cbStruct = (uint)Marshal.SizeOf<WinTrustFileInfo>(), pcwszFilePath = filePath };
        var fileInfoPtr = Marshal.AllocHGlobal(Marshal.SizeOf<WinTrustFileInfo>());
        try
        {
            Marshal.StructureToPtr(fileInfo, fileInfoPtr, false);
            var data = new WinTrustData
            {
                cbStruct = (uint)Marshal.SizeOf<WinTrustData>(),
                dwUIChoice = 2, // WTD_UI_NONE
                fdwRevocationChecks = 1, // WTD_REVOKE_WHOLECHAIN
                dwUnionChoice = 1, // WTD_CHOICE_FILE
                pFile = fileInfoPtr,
                dwStateAction = 0, // WTD_STATEACTION_IGNORE
                dwProvFlags = 0x80, // WTD_REVOCATION_CHECK_CHAIN_EXCLUDE_ROOT
            };
            var actionGenericVerifyV2 = new Guid("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");
            return WinVerifyTrust(IntPtr.Zero, ref actionGenericVerifyV2, ref data) == 0;
        }
        finally
        {
            Marshal.FreeHGlobal(fileInfoPtr);
        }
    }

    [DllImport("wintrust.dll", CharSet = CharSet.Unicode)]
    private static extern int WinVerifyTrust(IntPtr hwnd, ref Guid pgActionID, ref WinTrustData pWVTData);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WinTrustFileInfo
    {
        public uint cbStruct;
        public string pcwszFilePath;
        public IntPtr hFile;
        public IntPtr pgKnownSubject;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WinTrustData
    {
        public uint cbStruct;
        public IntPtr pPolicyCallbackData;
        public IntPtr pSIPClientData;
        public uint dwUIChoice;
        public uint fdwRevocationChecks;
        public uint dwUnionChoice;
        public IntPtr pFile;
        public uint dwStateAction;
        public IntPtr hWVTStateData;
        public IntPtr pwszURLReference;
        public uint dwProvFlags;
        public uint dwUIContext;
        public IntPtr pSignatureSettings;
    }
}
