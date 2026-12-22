using System.Text.RegularExpressions;

namespace Asterly.Api.Tests;

/// <summary>
/// Issue #906: <c>AsterlyHost.BuildWebApplicationAsync(args, configureBuilder, ct)</c> forwards
/// <c>machinePolicyRegistryValues: null</c>, and <c>MachinePolicy.ApplyRegistry</c> then opens the real
/// <c>HKLM\SOFTWARE\Policies\Asterly</c>. Any host-building test that does not pass values explicitly therefore
/// reads the machine it runs on: one unrelated policy value on the runner fails closed and silently rewrites what
/// the user-writable sources are allowed to say, so the same commit is green on one box and red on another.
/// The per-test fix (<see cref="TestMachinePolicy.Absent"/>) only holds until the next host-building test is added,
/// so this scans the test sources and fails on the unpinned call instead of on an unexplained CI difference.
/// </summary>
public class MachinePolicyTestIsolationTests
{
    /// <summary>Walks up from the test binaries to the folder holding Asterly.sln, so a stray file cannot pin a foreign tree.</summary>
    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Asterly.sln")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new FileNotFoundException("Asterly.sln was not found above the test binaries.");
    }

    [Fact]
    public void EveryTestHostBuildPinsMachinePolicyRegistryValues()
    {
        var testsDir = Path.Combine(RepoRoot(), "tests");
        Assert.True(Directory.Exists(testsDir), $"{testsDir} no longer exists; update this drift guard with it.");

        var unpinned = new List<string>();
        foreach (var file in Directory.EnumerateFiles(testsDir, "*.cs", SearchOption.AllDirectories))
        {
            // This file is the guard itself; the helper documents the rule.
            if (Path.GetFileName(file) is "MachinePolicyTestIsolationTests.cs" or "TestMachinePolicy.cs")
            {
                continue;
            }

            var source = File.ReadAllText(file);
            foreach (Match call in Regex.Matches(source, "BuildWebApplicationAsync\\s*\\("))
            {
                var arguments = ExtractArguments(source, call.Index + call.Length);
                if (arguments is null || !Pinned(arguments))
                {
                    unpinned.Add($"{Path.GetFileName(file)}:{1 + source.Substring(0, call.Index).Count(c => c == '\n')}");
                }
            }
        }

        Assert.True(unpinned.Count == 0,
            "These test host builds read the real HKLM policy key. Pass " +
            $"machinePolicyRegistryValues: TestMachinePolicy.Absent (or explicit values): {string.Join(", ", unpinned)}.");
    }

    /// <summary>
    /// A call is pinned only when it names <c>machinePolicyRegistryValues</c> and the value it names is not the literal
    /// <c>null</c>. Naming the argument is not enough: <c>null</c> is precisely the signal that makes
    /// <see cref="MachinePolicy.ApplyRegistry"/> open <c>HKLM\SOFTWARE\Policies\Asterly</c>, so accepting
    /// <c>machinePolicyRegistryValues: null</c> would let the loophole this guard exists to close pass green.
    /// </summary>
    private static bool Pinned(string arguments)
    {
        var match = Regex.Match(
            arguments,
            @"machinePolicyRegistryValues\s*:\s*(?<value>[^,()]*(\([^()]*\))?[^,()]*)",
            RegexOptions.Multiline);
        if (!match.Success)
        {
            return false;
        }

        return match.Groups["value"].Value.Trim() != "null";
    }

    /// <summary>
    /// Returns the text between the open paren at <paramref name="start"/> and its matching close paren, or null if
    /// the call is not balanced in the file. Scanning to the matching paren is what makes the guard correct for the
    /// multi-line calls every test here uses, where the 4th argument sits on its own line.
    /// </summary>
    private static string? ExtractArguments(string source, int start)
    {
        var depth = 1;
        var inString = false;
        var inChar = false;
        for (var i = start; i < source.Length; i++)
        {
            var c = source[i];
            if (inString)
            {
                if (c == '\\')
                {
                    i++;
                }
                else if (c == '"')
                {
                    inString = false;
                }

                continue;
            }

            if (inChar)
            {
                if (c == '\\')
                {
                    i++;
                }
                else if (c == '\'')
                {
                    inChar = false;
                }

                continue;
            }

            switch (c)
            {
                case '"':
                    inString = true;
                    break;
                case '\'':
                    inChar = true;
                    break;
                case '(':
                    depth++;
                    break;
                case ')':
                    if (--depth == 0)
                    {
                        return source[start..i];
                    }

                    break;
            }
        }

        return null;
    }
}
