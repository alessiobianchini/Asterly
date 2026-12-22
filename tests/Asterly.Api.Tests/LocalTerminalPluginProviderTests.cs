using Asterly.Api.Data;
using Asterly.Api.Plugins;
using Microsoft.Extensions.AI;

namespace Asterly.Api.Tests;

public class LocalTerminalPluginProviderTests
{
    [Fact]
    public void IsAllowedShell_AllowsConfiguredShellsAndRejectsArbitraryBinaries()
    {
        Assert.True(LocalTerminalPluginProvider.IsAllowedShell("powershell"));
        Assert.True(LocalTerminalPluginProvider.IsAllowedShell("pwsh"));
        Assert.True(LocalTerminalPluginProvider.IsAllowedShell("cmd"));
        Assert.True(LocalTerminalPluginProvider.IsAllowedShell("bash"));
        Assert.True(LocalTerminalPluginProvider.IsAllowedShell("sh"));

        Assert.False(LocalTerminalPluginProvider.IsAllowedShell("python"));
        Assert.False(LocalTerminalPluginProvider.IsAllowedShell("notepad.exe"));
        Assert.False(LocalTerminalPluginProvider.IsAllowedShell(string.Empty));
    }

    [Fact]
    public async Task TestConnectionAsync_ValidatesShellAndAllowedWorkspaces()
    {
        var provider = new LocalTerminalPluginProvider();
        var missingWs = new PluginRegistryEntry
        {
            Id = Guid.NewGuid(),
            Name = "term",
            Kind = LocalTerminalPluginProvider.PluginKind,
            EndpointOrCommand = OperatingSystem.IsWindows() ? "cmd" : "sh",
            ConfigJson = "{}"
        };

        var missingResult = await provider.TestConnectionAsync(missingWs, CancellationToken.None);
        Assert.False(missingResult.Ok);
        Assert.Contains("allowedWorkspaces", missingResult.Message, StringComparison.OrdinalIgnoreCase);

        var tempDir = Directory.CreateTempSubdirectory("mafbot-term-test-");
        try
        {
            var validEntry = new PluginRegistryEntry
            {
                Id = Guid.NewGuid(),
                Name = "term",
                Kind = LocalTerminalPluginProvider.PluginKind,
                EndpointOrCommand = OperatingSystem.IsWindows() ? "cmd" : "sh",
                ConfigJson = System.Text.Json.JsonSerializer.Serialize(new { allowedWorkspaces = tempDir.FullName })
            };

            var okResult = await provider.TestConnectionAsync(validEntry, CancellationToken.None);
            Assert.True(okResult.Ok);
            Assert.Contains("ready", okResult.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            tempDir.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task TerminalOutput_IsRedactedBeforeItIsReturned()
    {
        var tempDir = Directory.CreateTempSubdirectory("mafbot-term-redact-");
        try
        {
            var provider = new LocalTerminalPluginProvider();
            var entry = new PluginRegistryEntry
            {
                Id = Guid.NewGuid(),
                Name = "term",
                Kind = LocalTerminalPluginProvider.PluginKind,
                EndpointOrCommand = OperatingSystem.IsWindows() ? "cmd" : "sh",
                ConfigJson = System.Text.Json.JsonSerializer.Serialize(new
                {
                    allowedWorkspaces = tempDir.FullName,
                    timeoutSeconds = "30"
                })
            };
            var bot = new BotDefinition { Id = Guid.NewGuid(), Name = "Dev", ApprovalPolicy = ApprovalPolicy.None };
            var fn = Assert.IsAssignableFrom<AIFunction>(provider.CreateTools(entry, bot.ApprovalPolicy)[0]);
            const string token = "ghp_0123456789abcdefghij0123456789ABCDEF";

            var result = await fn.InvokeAsync(new AIFunctionArguments(new Dictionary<string, object?>
            {
                ["command"] = $"echo origin https://x-access-token:{token}@github.com/o/r.git",
                ["workingDirectory"] = tempDir.FullName
            }));

            var text = result?.ToString() ?? string.Empty;
            Assert.Contains("[exitCode: 0]", text);
            Assert.Contains("origin", text);
            Assert.DoesNotContain(token, text);
        }
        finally
        {
            tempDir.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task CreateTools_RespectsApprovalPolicyAndSandboxBoundary()
    {
        var tempDir = Directory.CreateTempSubdirectory("mafbot-term-exec-");
        var outsideDir = Directory.CreateTempSubdirectory("mafbot-term-outside-");
        try
        {
            var provider = new LocalTerminalPluginProvider();
            var entry = new PluginRegistryEntry
            {
                Id = Guid.NewGuid(),
                Name = "term",
                Kind = LocalTerminalPluginProvider.PluginKind,
                EndpointOrCommand = OperatingSystem.IsWindows() ? "cmd" : "sh",
                ConfigJson = System.Text.Json.JsonSerializer.Serialize(new
                {
                    allowedWorkspaces = tempDir.FullName,
                    timeoutSeconds = "30"
                })
            };

            var gatedBot = new BotDefinition
            {
                Id = Guid.NewGuid(),
                Name = "Dev",
                ApprovalPolicy = ApprovalPolicy.CriticalOnly
            };
            var gatedTools = provider.CreateTools(entry, gatedBot.ApprovalPolicy);
            Assert.Equal(2, gatedTools.Count);
            Assert.False(gatedTools[0] is ApprovalRequiredAIFunction);
            Assert.Equal("terminal_exec", gatedTools[0].Name);
            Assert.IsType<ApprovalRequiredAIFunction>(gatedTools[1]);
            Assert.Equal("terminal_exec_critical", gatedTools[1].Name);

            var alwaysBot = new BotDefinition
            {
                Id = Guid.NewGuid(),
                Name = "Dev",
                ApprovalPolicy = ApprovalPolicy.Always
            };
            var alwaysTools = provider.CreateTools(entry, alwaysBot.ApprovalPolicy);
            Assert.Single(alwaysTools);
            Assert.IsType<ApprovalRequiredAIFunction>(alwaysTools[0]);

            var readOnlyFn = Assert.IsAssignableFrom<AIFunction>(gatedTools[0]);
            var rejected = Assert.IsType<Asterly.Api.Plugins.ToolRefusalResult>(Asterly.Api.Plugins.ToolRefusalResult.FromFunctionResult(await readOnlyFn.InvokeAsync(new AIFunctionArguments(new Dictionary<string, object?>
            {
                ["command"] = "git commit -m x",
                ["workingDirectory"] = tempDir.FullName
            }))));
            Assert.Contains("not read-only", rejected.Message);

            const string privateCommandText = "do-not-echo-this-secret";
            var forbiddenToken = Assert.IsType<Asterly.Api.Plugins.ToolRefusalResult>(Asterly.Api.Plugins.ToolRefusalResult.FromFunctionResult(await readOnlyFn.InvokeAsync(new AIFunctionArguments(new Dictionary<string, object?>
            {
                ["command"] = $"echo {{ {privateCommandText} }}",
                ["workingDirectory"] = tempDir.FullName
            }))));
            Assert.Contains("contains '{'", forbiddenToken.Message);
            Assert.DoesNotContain(privateCommandText, forbiddenToken.Message);

            var nonPowerShellFilter = Assert.IsType<Asterly.Api.Plugins.ToolRefusalResult>(Asterly.Api.Plugins.ToolRefusalResult.FromFunctionResult(await readOnlyFn.InvokeAsync(new AIFunctionArguments(new Dictionary<string, object?>
            {
                ["command"] = "Where-Object { $_.Name -eq 'a' }",
                ["workingDirectory"] = tempDir.FullName
            }))));
            Assert.Contains("contains '{'", nonPowerShellFilter.Message);

            var escaping = Assert.IsType<Asterly.Api.Plugins.ToolRefusalResult>(Asterly.Api.Plugins.ToolRefusalResult.FromFunctionResult(await readOnlyFn.InvokeAsync(new AIFunctionArguments(new Dictionary<string, object?>
            {
                ["command"] = $"type \"{Path.Combine(outsideDir.FullName, "secret.txt")}\"",
                ["workingDirectory"] = tempDir.FullName
            }))));
            Assert.Contains("outside the allowed workspaces", escaping.Message);

            var adminMerge = Assert.IsType<Asterly.Api.Plugins.ToolRefusalResult>(Asterly.Api.Plugins.ToolRefusalResult.FromFunctionResult(await readOnlyFn.InvokeAsync(new AIFunctionArguments(new Dictionary<string, object?>
            {
                ["command"] = "gh pr merge 1 --admin",
                ["workingDirectory"] = tempDir.FullName
            }))));
            Assert.Contains("--admin", adminMerge.Message);

            var openBot = new BotDefinition
            {
                Id = Guid.NewGuid(),
                Name = "Dev",
                ApprovalPolicy = ApprovalPolicy.None
            };
            var openTools = provider.CreateTools(entry, openBot.ApprovalPolicy);
            var fn = Assert.IsAssignableFrom<AIFunction>(openTools[0]);

            var blockedResult = Assert.IsType<Asterly.Api.Plugins.ToolRefusalResult>(Asterly.Api.Plugins.ToolRefusalResult.FromFunctionResult(await fn.InvokeAsync(new AIFunctionArguments(new Dictionary<string, object?>
            {
                ["command"] = "echo should-not-run",
                ["workingDirectory"] = outsideDir.FullName
            }))));
            Assert.Contains("outside configured allowedWorkspaces", blockedResult.Message);

            var missingOutsideResult = Assert.IsType<Asterly.Api.Plugins.ToolRefusalResult>(Asterly.Api.Plugins.ToolRefusalResult.FromFunctionResult(await fn.InvokeAsync(new AIFunctionArguments(new Dictionary<string, object?>
            {
                ["command"] = "echo should-not-run",
                ["workingDirectory"] = Path.Combine(outsideDir.FullName, "does-not-exist")
            }))));
            Assert.Contains("outside configured allowedWorkspaces", missingOutsideResult.Message);

            var allowedResult = await fn.InvokeAsync(new AIFunctionArguments(new Dictionary<string, object?>
            {
                ["command"] = "echo hello-mafbot",
                ["workingDirectory"] = tempDir.FullName
            }));
            var text = allowedResult?.ToString() ?? string.Empty;
            Assert.Contains("[exitCode: 0]", text);
            Assert.Contains("hello-mafbot", text);
        }
        finally
        {
            tempDir.Delete(recursive: true);
            outsideDir.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData("git status --short", true)]
    [InlineData("git log --oneline -3; git diff --stat", true)]
    [InlineData("Get-ChildItem -Recurse | Select-String foo", true)]
    [InlineData("git commit -m x", false)]
    [InlineData("git push", false)]
    [InlineData("rm -rf .", false)]
    [InlineData("echo hi > file.txt", false)]
    [InlineData("ls $(whoami)", false)]
    [InlineData("git status && del x", false)]
    [InlineData("find . -name x -delete", false)]
    [InlineData("Remove-Item x", false)]
    [InlineData("", false)]
    // Real-world read-only commands bots issue.
    [InlineData("git status", true)]
    [InlineData("git log --oneline -n 20", true)]
    [InlineData("git diff --stat", true)]
    [InlineData("git --no-pager log -5", true)]
    [InlineData("git show HEAD --stat", true)]
    [InlineData("git remote -v", true)]
    [InlineData("git config --get user.name", true)]
    [InlineData("Select-String -Path *.cs -Pattern TODO", true)]
    [InlineData("Get-ChildItem -Recurse -Filter *.cs | Select-Object -First 5", true)]
    [InlineData("Get-ChildItem | Where-Object Length -gt 0 | Measure-Object", true)]
    [InlineData("Get-Content README.md -TotalCount 20", true)]
    [InlineData("cat README.md | grep foo | sort | uniq", true)]
    // Code execution through PowerShell script blocks / sub-expressions.
    [InlineData("Get-ChildItem | Where-Object { [IO.File]::Delete('x') }", false)]
    [InlineData("Get-Content ([IO.File]::WriteAllText('a','b'))", false)]
    [InlineData("Get-ChildItem | Sort-Object { ri x }", false)]
    // Path-qualified programs named like allowlisted commands.
    [InlineData(@".\cat.ps1", false)]
    [InlineData(@"& 'C:\tools\git.exe' status", false)]
    [InlineData("./ls", false)]
    // "Read" commands with options that write files or run programs.
    [InlineData("git diff --output=patch.txt", false)]
    [InlineData("git log -p --output=log.txt", false)]
    [InlineData("git -c core.pager=calc log", false)]
    [InlineData("git --config-env=core.fsmonitor=COMSPEC status", false)]
    [InlineData("sort -o out.txt in.txt", false)]
    [InlineData("uniq in.txt out.txt", false)]
    [InlineData("uniq - out.txt", false)]
    [InlineData("echo x | uniq - out.txt", false)]
    [InlineData("uniq file.txt", true)]
    [InlineData("sort a | uniq", true)]
    [InlineData("find . -fprint out.txt", false)]
    [InlineData("tree -o out.txt", false)]
    // State-changing git / unknown commands.
    [InlineData("git config user.name x", false)]
    [InlineData("git remote add evil https://example.com/x.git", false)]
    [InlineData("git checkout main", false)]
    [InlineData("cat x | tee y", false)]
    [InlineData("git status 2>&1", true)]
    [InlineData("cd D:\\Git\\Ale\\MAFBot; gh run list --limit 5 --json databaseId,displayTitle,conclusion,createdAt 2>&1", true)]
    [InlineData("gh issue create --title x", false)]
    // #105: allowlisted commands with options that run programs or print secrets.
    [InlineData("rg --pre sh x .", false)]
    [InlineData("rg --pre=sh x", false)]
    [InlineData("rg --pre-glob *.txt --pre sh x", false)]
    [InlineData("gh auth status --show-token", false)]
    [InlineData("gh auth status -t", false)]
    [InlineData("gh auth status -at", false)]
    [InlineData("gh auth token", false)]
    [InlineData("sort --compress-program=sh f", false)]
    [InlineData("sort --compress-prog=sh f", false)]
    [InlineData("sort --outp=out.txt in.txt", false)]
    [InlineData("sort -uo out.txt in.txt", false)]
    [InlineData("git diff --outp=patch.txt", false)]
    // Quoting/escaping that hides a denied option from the lexical check.
    [InlineData("rg --p're' sh x .", false)]
    [InlineData("rg \"--pre\" sh x .", false)]
    [InlineData("rg $'--pre' sh x .", false)]
    [InlineData("gh auth status --show-tok\"en\"", false)]
    [InlineData(@"gh auth status -\t", false)]
    [InlineData(@"find . -e\xec touch pwned ;", false)]
    [InlineData(@"find . \-exec touch pwned ;", false)]
    [InlineData("find . -ex^ec touch pwned", false)]
    // Legitimate read-only commands stay read-only.
    [InlineData("gh auth status", true)]
    [InlineData("gh pr list --state open --limit 5", true)]
    [InlineData("rg -n TODO src", true)]
    [InlineData("rg --files", true)]
    [InlineData("sort -n -k2 data.txt", true)]
    [InlineData("grep -n \"foo bar\" README.md", true)]
    [InlineData("git log --oneline -5", true)]
    [InlineData("Select-String -Path a.ts,b.ts -Pattern 'foo'", true)]
    [InlineData("Where-Object { $_.Name -eq 'a' }", true)]
    [InlineData("Where-Object { $_.Name -ne 'a' }", true)]
    [InlineData("Where-Object { $_.Name -like 'a*' }", true)]
    [InlineData("Where-Object { $_.Name -notlike 'a*' }", true)]
    [InlineData("Where-Object { $_.Name -match 'a' }", true)]
    [InlineData("Where-Object { $_.Name -notmatch 'a' }", true)]
    [InlineData("Where-Object { $_.Name -contains 'a' }", true)]
    [InlineData("Where-Object { $_.Name -notcontains 'a' }", true)]
    [InlineData("Get-ChildItem -Path src -Recurse -Include *.tsx -Exclude *.test.tsx | Where-Object { $_.FullName -notmatch 'node_modules' } | Select-Object -First 20", true)]
    // Script blocks remain forbidden unless they match the single supported Where-Object comparison form.
    [InlineData("Where-Object { Remove-Item $_ }", false)]
    [InlineData("Where-Object { $_.Delete() }", false)]
    [InlineData("Where-Object { & calc }", false)]
    [InlineData("Where-Object { $_.Name -eq (Get-Secret) }", false)]
    [InlineData("Where-Object { $x = 1 }", false)]
    [InlineData("Where-Object { { } }", false)]
    [InlineData("ForEach-Object { $_.Name }", false)]
    [InlineData("Where-Object { $_.Name -eq 'a'; Remove-Item x }", false)]
    [InlineData("Where-Object { $_.Name -eq '$(Get-Secret)' }", false)]
    [InlineData("Where-Object { $_.Name -eq 'a`b' }", false)]
    [InlineData("Where-Object { $_.Name -eq 'a\"b' }", false)]
    [InlineData("Where-Object { $_.Name -eq 'a''b' }", false)]
    [InlineData("Where-Object { $_.Name -eq '{' }", false)]
    [InlineData("Where-Object { $_.Name -like '_.*? - \\ /:^[]+, @#%=~' }", true)]
    // Literals are restricted to ASCII data so PowerShell's Unicode quote characters cannot hide commands.
    [InlineData("Get-ChildItem | Where-Object { $_.Name -eq 'a\u2019 | Out-File \u2018victim.txt' }", false)]
    [InlineData("Get-ChildItem | Where-Object { $_.Name -eq 'a\u2019 | Set-Content \u2018victim.txt' }", false)]
    [InlineData("Get-ChildItem | Where-Object { $_.Name -eq 'a\u2019 | Add-Content \u2018victim.txt' }", false)]
    [InlineData("Get-ChildItem | Where-Object { $_.Name -eq 'a\u2019 | Tee-Object \u2018victim.txt' }", false)]
    [InlineData("Where-Object { $_.Name -eq 'a\u2018b' }", false)]
    [InlineData("Where-Object { $_.Name -eq 'a\u2019b' }", false)]
    [InlineData("Where-Object { $_.Name -eq 'a\u201Ab' }", false)]
    [InlineData("Where-Object { $_.Name -eq 'a\u201Bb' }", false)]
    [InlineData("Where-Object { $_.Name -eq 'a\u201Cb' }", false)]
    [InlineData("Where-Object { $_.Name -eq 'a\u201Db' }", false)]
    [InlineData("Where-Object { $_.Name -eq 'a\u201Eb' }", false)]
    [InlineData("Where-Object { $_.Name -eq 'a|b' }", false)]
    [InlineData("Where-Object { $_.Name -eq 'a&b' }", false)]
    [InlineData("Where-Object { $_.Name -eq 'a<b' }", false)]
    [InlineData("Where-Object { $_.Name -eq 'a>b' }", false)]
    [InlineData("Where-Object { $_.Name-eq 'a' }", false)]
    [InlineData("Where-Object { $_.Name -eq'a' }", false)]
    [InlineData("Where-Object { $_.Name -eq 'a' } | Where-Object { $_.Name -eq 'b' }", false)]
    [InlineData("Where-Object -FilterScript { $_.Name -eq 'a' }", false)]
    [InlineData("Where-Object -FilterScript:$true { $_.Name -eq 'a' }", false)]
    [InlineData("Select-String -Path a.ts,b.ts -Pattern'foo'", false)]
    [InlineData("ls src", true)]
    [InlineData("cat README.md", true)]
    // #457: the read-only commands AGENTS.md prescribes for worktree inspection.
    [InlineData(@"git -C C:\Git\Ale\asterly-work status --porcelain", true)]
    [InlineData(@"git -C C:\Git\Ale\asterly-work log --oneline -3", true)]
    [InlineData(@"git --no-pager -C . worktree list", true)]
    [InlineData("git worktree list", true)]
    [InlineData("git worktree list --porcelain", true)]
    [InlineData("git branch -r", true)]
    [InlineData("git branch --list", true)]
    [InlineData("git branch --show-current", true)]
    [InlineData("git branch --list feature*", true)]
    // The same verbs in their writing forms stay behind the approval channel.
    [InlineData(@"git worktree add C:\Git\Ale\asterly-work\x branch", false)]
    [InlineData(@"git worktree remove --force C:\Git\Ale\asterly-work\x", false)]
    [InlineData("git worktree prune", false)]
    [InlineData("git worktree lock x", false)]
    [InlineData("git branch feature/new-one", false)]
    [InlineData("git branch -D feature", false)]
    [InlineData("git branch -d feature", false)]
    [InlineData("git branch -m a b", false)]
    [InlineData("git branch -rd origin/feature", false)]
    [InlineData("git branch --set-upstream-to=origin/main", false)]
    [InlineData("git branch --edit-description", false)]
    [InlineData("git -C C:\\Git\\Ale\\asterly-work commit -m x", false)]
    [InlineData("git -C", false)]
    // Git global options are case-sensitive, so only "-P" (--no-pager) is safe; "-p"/"--paginate" force output
    // through the pager, which can exec programs, and stay behind the approval channel.
    [InlineData("git -P log --oneline -1", true)]
    [InlineData("git -p log --oneline -1", false)]
    [InlineData("git --paginate log", false)]
    // A "-C" whose path slot holds an option names no repository we can validate, so it is not read-only.
    [InlineData("git -C --no-pager status", false)]
    [InlineData("git -C -x log", false)]
    [InlineData(@"git -C C:\Git\Ale\asterly-work push", false)]
    public void TerminalCommandClassifier_IsConservative(string command, bool expected)
    {
        Assert.Equal(expected, TerminalCommandClassifier.IsReadOnly(command));
    }

    [Theory]
    [InlineData("Get-ChildItem -Path src -Recurse -Include *.tsx -Exclude *.test.tsx | Where-Object { $_.FullName -notmatch 'node_modules' } | Select-Object -First 20", true, null)]
    [InlineData("Select-String -Path a.ts,b.ts -Pattern 'foo'", true, null)]
    [InlineData("Select-String -Path a.ts,b.ts -Pattern'foo'", false, "contains a quote inside a token")]
    public void TerminalCommandClassifier_ReportsWhyActualPowerShellFormsAreRejected(
        string command,
        bool expected,
        string? expectedReason)
    {
        var actual = TerminalCommandClassifier.TryClassifyReadOnly(
            command, out _, out var reason, allowPowerShellFilter: true);

        Assert.Equal(expected, actual);
        Assert.Equal(expectedReason, reason);
        Assert.True(reason is null || reason.Length <= 40);
    }

    [Fact]
    public void TerminalCommandClassifier_MasksOnlySafeWhereObjectFilterForWorkspaceCheck()
    {
        const string command = "Get-ChildItem -Path src -Recurse -Include *.tsx -Exclude *.test.tsx | Where-Object { $_.FullName -notmatch 'node_modules' } | Select-Object -First 20";
        var tempDir = Directory.CreateTempSubdirectory("mafbot-ws-filter-");
        try
        {
            Assert.True(TerminalCommandClassifier.TryClassifyReadOnly(
                command, out var workspaceCommand, out _, allowPowerShellFilter: true));
            Assert.DoesNotContain("$_", workspaceCommand);
            Assert.False(TerminalCommandClassifier.ReferencesOutsideWorkspace(
                workspaceCommand, tempDir.FullName, [tempDir.FullName], "powershell"));
            Assert.False(TerminalCommandClassifier.TryClassifyReadOnly(
                command,
                out _,
                out var nonPowerShellReason,
                allowPowerShellFilter: false));
            Assert.Equal("contains '{' in an unsupported form", nonPowerShellReason);
        }
        finally
        {
            tempDir.Delete(recursive: true);
        }
    }

    private static readonly string Workspace = Path.Combine(Path.GetTempPath(), "mafbot-ws-root");

    [Theory]
    // Stays inside the workspace.
    [InlineData("git status", "powershell", false)]
    [InlineData("git log main..feature --format=%h%x09%s", "powershell", false)]
    [InlineData("git show HEAD~1 --stat", "bash", false)]
    [InlineData("cat src/app.cs", "bash", false)]
    [InlineData(@"Get-Content .\src\app.cs", "powershell", false)]
    [InlineData("cat src/../README.md", "bash", false)]
    [InlineData("dir /s /b", "cmd", false)]
    [InlineData("findstr /i todo *.cs", "cmd", false)]
    // Parent traversal.
    [InlineData("cat ../secret.txt", "bash", true)]
    [InlineData(@"Get-Content ..\..\Windows\win.ini", "powershell", true)]
    [InlineData("cat src/../../x", "bash", true)]
    [InlineData("git diff --no-index ../a b", "powershell", true)]
    // Absolute paths outside the workspace.
    [InlineData(@"Get-Content C:\Windows\win.ini", "powershell", true)]
    [InlineData(@"Get-Content -Path:C:\Windows\win.ini", "powershell", true)]
    [InlineData("cat /etc/passwd", "bash", true)]
    [InlineData(@"type \\server\share\x", "cmd", true)]
    [InlineData("dir /s", "powershell", true)]
    // Home directory and environment variables.
    [InlineData("cat ~/.ssh/id_rsa", "bash", true)]
    [InlineData(@"Get-Content $env:USERPROFILE\.ssh\id_rsa", "powershell", true)]
    [InlineData("cat $HOME/.bashrc", "bash", true)]
    [InlineData(@"type %USERPROFILE%\x", "cmd", true)]
    // PowerShell provider drives (environment, registry, certificates).
    [InlineData("Get-ChildItem Env:", "powershell", true)]
    [InlineData(@"Get-ChildItem HKLM:\SOFTWARE", "powershell", true)]
    [InlineData(@"Get-ChildItem Cert:\", "powershell", true)]
    // Provider-qualified paths bypass drive names.
    [InlineData(@"Get-Content FileSystem::C:\Windows\win.ini", "powershell", true)]
    [InlineData(@"Get-Content Microsoft.PowerShell.Core\FileSystem::C:\Windows\win.ini", "powershell", true)]
    // A short option with its value attached ("-f<file>").
    [InlineData("grep -f../../etc/passwd x", "bash", true)]
    [InlineData(@"findstr -gC:\Windows\win.ini x", "powershell", true)]
    // Wildcards that can match "..".
    // #104: shell quoting/escaping that the shell resolves to ".." or an absolute path at runtime.
    [InlineData("cat '.''.'/x", "bash", true)]
    [InlineData("cat '.''.'/x", "sh", true)]
    [InlineData("cat .\".\"/x", "bash", true)]
    [InlineData("cat .\".\"/x", "sh", true)]
    [InlineData(@"cat $'\x2e\x2e'/x", "bash", true)]
    [InlineData(@"cat $'\x2e\x2e'/x", "sh", true)]
    [InlineData(@"cat $'\057etc\057passwd'", "bash", true)]
    [InlineData(@"cat $'\057etc\057passwd'", "sh", true)]
    [InlineData(@"cat \.\./x", "bash", true)]
    [InlineData("cat .`./x", "powershell", true)]
    [InlineData(@"type .^.\x", "cmd", true)]
    [InlineData("cat \"README.md\"", "bash", false)]
    [InlineData("grep -n \"foo bar\" src", "bash", false)]
    [InlineData("ls src", "bash", false)]
    [InlineData("cat .?/secret", "bash", true)]
    [InlineData("cat .*/secret", "bash", true)]
    [InlineData(@"Get-Content .[.]\secret", "powershell", true)]
    // Ordinary options and wildcards stay allowed.
    [InlineData("ls **/*.cs", "bash", false)]
    [InlineData("cat *.md .gitignore", "bash", false)]
    [InlineData("grep -rn foo src", "bash", false)]
    [InlineData("Get-ChildItem -Recurse -Filter *.cs", "powershell", false)]
    // #457: "-C <path>" chooses the repository, so its path is checked like any other argument.
    [InlineData("git -C src status", "powershell", false)]
    [InlineData("git -C . worktree list", "powershell", false)]
    [InlineData(@"git -C C:\Windows status", "powershell", true)]
    [InlineData(@"git -C ..\..\outside log", "powershell", true)]
    [InlineData(@"git -C:../../outside status", "powershell", true)]
    [InlineData("git -C.. log", "powershell", true)]
    [InlineData("git -Csrc status", "powershell", false)]
    public void TerminalCommandClassifier_ReferencesOutsideWorkspace(string command, string shell, bool expected)
    {
        Assert.Equal(expected, TerminalCommandClassifier.ReferencesOutsideWorkspace(command, Workspace, [Workspace], shell));
    }

    [Fact]
    public void TerminalCommandClassifier_SymlinkInsideWorkspacePointingOutside_IsRejected()
    {
        var root = Directory.CreateTempSubdirectory("mafbot-ws-link-");
        var outside = Directory.CreateTempSubdirectory("mafbot-ws-outside-");
        try
        {
            Directory.CreateDirectory(Path.Combine(root.FullName, "src"));
            try
            {
                Directory.CreateSymbolicLink(Path.Combine(root.FullName, "escape"), outside.FullName);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                // Creating symlinks needs Developer Mode or admin rights on Windows: nothing to test here.
                return;
            }

            string[] roots = [root.FullName];
            Assert.True(TerminalCommandClassifier.ReferencesOutsideWorkspace("cat escape/secret.txt", root.FullName, roots, "bash"));
            Assert.True(TerminalCommandClassifier.ReferencesOutsideWorkspace("ls escape", root.FullName, roots, "bash"));
            Assert.True(TerminalCommandClassifier.ReferencesOutsideWorkspace("cat ../escape/x", Path.Combine(root.FullName, "src"), roots, "bash"));
            Assert.False(TerminalCommandClassifier.ReferencesOutsideWorkspace("ls src", root.FullName, roots, "bash"));
        }
        finally
        {
            root.Delete(recursive: true);
            outside.Delete(recursive: true);
        }
    }

    [Fact]
    public void TerminalCommandClassifier_AbsolutePathInsideWorkspace_IsAllowed()
    {
        var inside = Path.Combine(Workspace, "src", "app.cs");
        Assert.False(TerminalCommandClassifier.ReferencesOutsideWorkspace($"Get-Content \"{inside}\"", Workspace, [Workspace], "powershell"));
    }
}
