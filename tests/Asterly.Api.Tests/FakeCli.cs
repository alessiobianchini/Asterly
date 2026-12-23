namespace Asterly.Api.Tests;

/// <summary>
/// Issue 905: the fake CLI used to be a one-liner handed to <c>cmd.exe /c</c>, so what the process
/// actually did depended on how that machine's shell parses <c>&amp;</c>/<c>;</c> sequencing and on any
/// AutoRun hook in the registry. A generated script file run with <c>/d /c</c> drops both dependencies:
/// commands execute strictly in file order, and <c>/d</c> disables AutoRun. Each call gets its own
/// script in a directory this fixture owns, so no other test can create or delete files under it.
/// Issue 910: the fixture is disposable, so the directory and every script in it are removed when the test
/// that created them finishes. xUnit v2 builds and disposes a test class once per test, so a run creates one
/// directory per test rather than one per class; disposing each is what keeps TEMP bounded. The scripts
/// contain only shaped-but-fake values, and disposing them bounds how long a cleartext copy sits there (see
/// the PR #909 security review). Classes using this fixture belong to <see cref="FakeCliCollection"/> so a
/// teardown cannot overlap another test's writes.
/// </summary>
internal sealed class FakeCli : IDisposable
{
    /// <summary>Prefix of every directory this fixture owns. Nothing else may match it.</summary>
    internal const string DirectoryPrefix = "asterly-fake-cli-";

    // Issue 915: the ledger is part of the instance, so there is no FakeCli that can be disposed without a
    // reporting target. A fixture created without one is not constructible, which is what keeps a later
    // revert to the silent path from compiling.
    private readonly FakeCliLedger _ledger;

    public string WorkingDirectory { get; } = NewWorkingDirectory();

    /// <summary>Creates a directory owned by this instance. Each test gets exactly one, and disposes it.</summary>
    public static FakeCli Create(FakeCliLedger ledger) => new(ledger);

    private FakeCli(FakeCliLedger ledger) => _ledger = ledger;

    private static string NewWorkingDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), $"{DirectoryPrefix}{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    public (string Shell, IReadOnlyList<string> Args) Command(string[] windowsLines, string[] posixLines, string? workingDirectory = null)
    {
        var lines = OperatingSystem.IsWindows() ? windowsLines : posixLines;
        var script = Write(lines, workingDirectory ?? WorkingDirectory);
        return OperatingSystem.IsWindows()
            ? ("cmd.exe", ["/d", "/c", script])
            : ("/bin/sh", [script]);
    }

    public void Dispose() => Delete(WorkingDirectory, _ledger);

    /// <summary>
    /// Issue 915: same best-effort deletion, reporting to <paramref name="ledger"/> if it gives up, so a leak is
    /// counted instead of vanishing. This is the only deletion path a fixture can take: the parameterless
    /// overload is private and unreachable, so nothing can quietly go back to deleting in silence.
    /// </summary>
    internal static void Delete(string path, FakeCliLedger ledger)
    {
        if (!Delete(path))
        {
            ledger.RecordFailedDelete(path);
        }
    }

    /// <returns>False when every retry gave up - the caller above turns that into a ledger entry (#915).</returns>
    private static bool Delete(string path)
    {
        for (var attempt = 1; attempt <= 5; attempt++)
        {
            try
            {
                Directory.Delete(path, recursive: true);
                return true;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                if (attempt < 5)
                {
                    Thread.Sleep(50);
                }
            }
        }

        return false;
    }

    /// <summary>Every directory this fixture family has left under TEMP; used by the teardown guard.</summary>
    internal static string[] Leftovers()
    {
        try
        {
            return Directory.GetDirectories(Path.GetTempPath(), DirectoryPrefix + "*");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private static string Write(string[] lines, string directory)
    {
        var (fileName, prefix, eol) = OperatingSystem.IsWindows()
            ? ($"fake-{Guid.NewGuid():N}.bat", "@echo off", "\r\n")
            : ($"fake-{Guid.NewGuid():N}.sh", "#!/bin/sh", "\n");
        File.WriteAllText(Path.Combine(directory, fileName),
            string.Join(eol, [prefix, .. lines]) + eol);
        return Path.Combine(directory, fileName);
    }
}
