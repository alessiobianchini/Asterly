using Microsoft.Win32;

namespace Asterly.Desktop;

/// <summary>
/// The HKCU values <see cref="DesktopPreferences"/> reads and writes, behind one seam so a test can replace the
/// machine's own registry (#1010). The decision about <em>which</em> key or value name answers a preference stays in
/// <see cref="DesktopPreferences"/>; this only performs the read or the write, so the legacy-key fallback and the
/// #433 migration remain observable from a test.
/// </summary>
internal interface IPreferenceStore
{
    /// <summary>The raw value, or null when the key or the value is not there. Never creates a key.</summary>
    object? ReadValue(string keyPath, string valueName);

    /// <summary>Stores a DWORD, creating the key when it does not exist yet.</summary>
    void WriteNumber(string keyPath, string valueName, int value);

    /// <summary>Stores a string, creating the key when it does not exist yet.</summary>
    void WriteString(string keyPath, string valueName, string value);

    /// <summary>Removes one value. A key or a value that is not there is not an error, matching the old call.</summary>
    void RemoveValue(string keyPath, string valueName);
}

/// <summary>
/// The real registry-backed store. This is the only type in the desktop project that touches
/// <see cref="Registry.CurrentUser"/>, which is what keeps a unit run from reading or writing the hive of the machine
/// that runs the suite.
/// </summary>
internal sealed class RegistryPreferenceStore : IPreferenceStore
{
    /// <summary>The instance production uses.</summary>
    internal static readonly RegistryPreferenceStore Shared = new();

    private RegistryPreferenceStore()
    {
    }

    public object? ReadValue(string keyPath, string valueName)
    {
        using var key = Registry.CurrentUser.OpenSubKey(keyPath, writable: false);
        return key?.GetValue(valueName);
    }

    public void WriteNumber(string keyPath, string valueName, int value)
    {
        using var key = OpenForWrite(keyPath);
        key.SetValue(valueName, value, RegistryValueKind.DWord);
    }

    public void WriteString(string keyPath, string valueName, string value)
    {
        using var key = OpenForWrite(keyPath);
        key.SetValue(valueName, value);
    }

    public void RemoveValue(string keyPath, string valueName)
    {
        // No CreateSubKey here: deleting something that was never there must not leave an empty key behind.
        using var key = Registry.CurrentUser.OpenSubKey(keyPath, writable: true);
        key?.DeleteValue(valueName, throwOnMissingValue: false);
    }

    private static RegistryKey OpenForWrite(string keyPath) =>
        Registry.CurrentUser.OpenSubKey(keyPath, writable: true) ?? Registry.CurrentUser.CreateSubKey(keyPath);
}
