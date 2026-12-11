using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using System.Text.RegularExpressions;
using Factory.Engine.Runs;
using Xunit;

namespace Factory.Engine.Tests;

public sealed class AntigravityRulesTests : IDisposable
{
    private const string ClientRoot = "C:/factory/client";
    private const string JobFolder = "C:/factory/client/jobs/7";
    private const string Worktree = "C:/factory/client/jobs/7/worktree";
    private const string StartFolder = "C:/factory/start";
    private const string ShowRule = "Bash(git -C {worktree} show:*)";
    private const string StartFolderDeny = "write_file(C:/factory/start)";

    private readonly string _root = Path.Combine(CodexRunner.ToRealPath(Path.GetTempPath()), "factory-agyrules-" + Guid.NewGuid().ToString("N"));
    private readonly string _treeJobFolder;

    public AntigravityRulesTests()
    {
        _treeJobFolder = Path.Combine(_root, "client", "jobs", "7");
        Directory.CreateDirectory(Path.Combine(_treeJobFolder, "worktree"));
        Directory.CreateDirectory(Path.Combine(_treeJobFolder, "round-1", "attempt-1"));
        Directory.CreateDirectory(Path.Combine(_treeJobFolder, "round-2"));
        Directory.CreateDirectory(Path.Combine(_treeJobFolder, "notes"));
        File.WriteAllText(Path.Combine(_treeJobFolder, "round-3"), "a file, not a folder");
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private static AgentRunRequest CreateRequest(string[] allowList, string clientRoot = ClientRoot, string jobFolder = JobFolder, string worktree = Worktree, string[]? denyRules = null)
    {
        return new AgentRunRequest
        {
            ClientRoot = clientRoot,
            WorktreeFolder = worktree,
            JobFolder = jobFolder,
            CommonPrompt = "Common prompt.",
            Model = "gemini-4-hydrogen-low",
            AllowList = allowList,
            DenyRules = denyRules ?? [],
            TimeLimit = TimeSpan.FromMinutes(1),
        };
    }

    private AgentRunRequest CreateTreeRequest(string[] allowList)
    {
        return CreateRequest(allowList, Path.Combine(_root, "client"), _treeJobFolder, Path.Combine(_treeJobFolder, "worktree"));
    }

    private static IReadOnlyList<string> Allow(string rule)
    {
        return AntigravityRules.Build(CreateRequest([rule]), StartFolder).Allow;
    }

    [Theory]
    [InlineData("Read({worktree}/src/app.cs)", "read_file(C:/factory/client/jobs/7/worktree/src/app.cs)")]
    [InlineData("Read(docs/**)", "read_file(C:/factory/client/docs)")]
    [InlineData("Read(./docs/guide.md)", "read_file(C:/factory/client/docs/guide.md)")]
    [InlineData("Read(C:/factory/shared/**)", "read_file(C:/factory/shared)")]
    [InlineData("Write({worktree}/**)", "write_file(C:/factory/client/jobs/7/worktree)")]
    [InlineData("Edit({worktree}/**)", "write_file(C:/factory/client/jobs/7/worktree)")]
    [InlineData("Write({jobFolder}/spec.md)", "write_file(C:/factory/client/jobs/7/spec.md)")]
    [InlineData("Write(knowledge/**)", "write_file(C:/factory/client/knowledge)")]
    [InlineData("Bash({worktree}/tests/check.sh)", @"command(regex:C:/factory/client/jobs/7/worktree/tests/check\.sh)")]
    [InlineData("Bash(pwsh -NoProfile -File {worktree}/tests/check.ps1)", @"command(regex:pwsh -NoProfile -File C:/factory/client/jobs/7/worktree/tests/check\.ps1)")]
    [InlineData("Bash(git -C {worktree} status --porcelain)", "command(regex:git -C C:/factory/client/jobs/7/worktree status --porcelain)")]
    [InlineData(ShowRule, @"command(regex:git -C C:/factory/client/jobs/7/worktree show( [^;&|<>`$(){}\r\n]*)?)")]
    [InlineData("Bash(dotnet test * --no-build)", @"command(regex:dotnet test [^;&|<>`$(){}\r\n]* --no-build)")]
    [InlineData("Bash(git status*)", @"command(regex:git status[^;&|<>`$(){}\r\n]*)")]
    [InlineData(@"Bash(echo \ . + ? ( ) | [ ] { } ^ $)", @"command(regex:echo \\ \. \+ \? \( \) \| \[ \] \{ \} \^ \$)")]
    [InlineData("mcp__tracker__get_issue", "mcp(tracker/get_issue)")]
    [InlineData("mcp__chrome-devtools__take_screenshot", "mcp(chrome-devtools/take_screenshot)")]
    [InlineData("mcp__tracker", "mcp(tracker/*)")]
    public void Build_AllowRule_GivesItsAgyRules(string rule, params string[] expected)
    {
        Assert.Equal(expected, Allow(rule));
    }

    [Theory]
    [InlineData("git -C C:/factory/client/jobs/7/worktree show", true)]
    [InlineData("git -C C:/factory/client/jobs/7/worktree show HEAD~1 --stat", true)]
    [InlineData("git -C C:/factory/client/jobs/7/worktree showx", false)]
    [InlineData("git -C C:/factory/client/jobs/7/worktree show HEAD; echo x > file", false)]
    [InlineData("git -C C:/factory/client/jobs/7/worktree show HEAD && echo x", false)]
    [InlineData("git -C C:/factory/client/jobs/7/worktree show HEAD | Out-File x", false)]
    [InlineData("git -C C:/factory/client/jobs/7/worktree show $(Remove-Item x)", false)]
    [InlineData("git -C C:/factory/client/jobs/7/worktree show `Remove-Item x`", false)]
    [InlineData("git -C C:/factory/client/jobs/7/worktree show HEAD\nRemove-Item x", false)]
    public void Build_PrefixRule_MatchesOneCommandWithSafeArgumentsOnly(string commandLine, bool matches)
    {
        string rule = Assert.Single(Allow(ShowRule));
        string pattern = rule["command(regex:".Length..^1];

        Assert.DoesNotContain(".*", pattern, StringComparison.Ordinal);
        Assert.Equal(matches, Regex.IsMatch(commandLine, $"^(?:{pattern})$"));
    }

    [Theory]
    [InlineData("Get-Content C:/factory/worktree/a.txt", true)]
    [InlineData("Get-ChildItem src", true)]
    [InlineData("Select-String -Path src/a.cs -Pattern foo", true)]
    [InlineData("Get-ChildItem", true)]
    [InlineData("Get-ChildItem -Recurse -Filter *.cs /factory/src/", true)]
    [InlineData("Get-Content 'C:/factory/worktree/a b.txt'", true)]
    [InlineData("Select-String -Path src/a.cs -Pattern \"foo bar\"", true)]
    [InlineData(@"Select-String -Pattern 'class \w+: (Base|Other)$' src/a.cs", true)]
    [InlineData("Select-String -Pattern 'http://host/x; 100%' -Path src/a.cs", true)]
    [InlineData("Select-String -Pattern 'a'", true)]
    [InlineData("Select-String -Path src/a.cs -Pattern 'http://host/x'", false)]
    [InlineData(@"Select-String -- -Pattern '\\host\share\x'", false)]
    [InlineData("Select-String -- -Pattern '//host/share/x'", false)]
    [InlineData("Select-String -Pattern 'a' -- -Pattern '//host/share/x'", false)]
    [InlineData("Select-String -Pattern 'a' -Pattern '//host/share/x'", false)]
    [InlineData("Select-String -Pattern '' src/a.cs", true)]
    [InlineData("Select-String -Pattern 'a' -Path 'Env:'", false)]
    [InlineData("Select-String -Path 'Env:' -Pattern 'a'", false)]
    [InlineData("Select-String -Pattern 'a' //host/share/x", false)]
    [InlineData("Select-String -Pattern 'a'b' src/a.cs", false)]
    [InlineData("Select-String -Pattern 'a''; Remove-Item x' src/a.cs", false)]
    [InlineData("Select-String -Pattern 'a\u2019; Remove-Item x' src/a.cs", false)]
    [InlineData("Select-String -Pattern 'a\"b' src/a.cs", false)]
    [InlineData("Select-String -Pattern 'a`b' src/a.cs", false)]
    [InlineData("Select-String -Pattern 'a\nb' src/a.cs", false)]
    [InlineData("Select-String -Pattern 'a'; Remove-Item x", false)]
    [InlineData("Select-String -Pattern \"$(Remove-Item x)\" src/a.cs", false)]
    [InlineData("Select-String -Pattern:'Env:' src/a.cs", false)]
    [InlineData("Get-Content -Pattern 'Env:'", false)]
    [InlineData("Get-ChildItem -Pattern 'a; b'", false)]
    [InlineData("Get-ChildItem Env:", false)]
    [InlineData("Get-ChildItem Env:/", false)]
    [InlineData("Get-Content HKLM:/x", false)]
    [InlineData("Get-Content Variable:/x", false)]
    [InlineData("Get-Content FileSystem::C:/x", false)]
    [InlineData("Get-Content 'Env:'", false)]
    [InlineData("Get-Content \"HKLM:/x\"", false)]
    [InlineData("Get-Content 'a Env:'", false)]
    [InlineData("Get-Content -Path:C:/x", false)]
    [InlineData("Get-Content C:x", false)]
    [InlineData(@"Get-Content C:\x", false)]
    [InlineData("Get-Content //host/share/x", false)]
    [InlineData("Get-Content C://x", false)]
    [InlineData("Get-Content src//a.txt", false)]
    [InlineData("Get-Content /\"/host/share/x\"", false)]
    [InlineData("Get-Content /'/host/share/x'", false)]
    [InlineData("Get-Content \"/\"/host/x", false)]
    [InlineData("Get-Content \u201C/\u201D/host/x", false)]
    [InlineData("Get-ChildItem /'/host/share/x'", false)]
    [InlineData("Select-String -Path /\"/host/share/x\" -Pattern foo", false)]
    [InlineData("Get-Content \"a b:/x\"", false)]
    [InlineData("Get-Content 'a b:/x'", false)]
    [InlineData("Get-Content @name", false)]
    [InlineData("Get-Content a\"b", false)]
    [InlineData("Get-Content 'C:/x\"", false)]
    [InlineData("Get-Content a.txt; Remove-Item a.txt", false)]
    [InlineData("Get-Content a.txt | Out-File b.txt", false)]
    [InlineData("Get-Content $(Remove-Item a.txt)", false)]
    [InlineData("Get-Content a.txt\nRemove-Item a.txt", false)]
    [InlineData("Get-Contentx a.txt", false)]
    [InlineData("Remove-Item a.txt", false)]
    public void Build_PlainRead_AllowsTheReadCommandsWithFileArgumentsOnly(string commandLine, bool matches)
    {
        IReadOnlyList<string> allow = Allow("Read");
        string[] patterns = [.. allow.Skip(1).Select(rule => rule["command(regex:".Length..^1])];

        Assert.Equal("read_file(*)", allow[0]);
        Assert.Equal(["Get-ChildItem(", "Get-Content(", "Select-String("], patterns.Select(pattern => pattern[..(pattern.IndexOf('(') + 1)]));
        Assert.All(patterns, pattern => Assert.DoesNotContain(".*", pattern, StringComparison.Ordinal));
        Assert.Equal(matches, patterns.Any(pattern => Regex.IsMatch(commandLine, $"^(?:{pattern})$")));
    }

    [Theory]
    [Trait("Category", "Slow")]
    [InlineData("Select-String -Pattern 'a; Set-Content marker.txt x' a.txt")]
    [InlineData("Select-String -Pattern 'a | Set-Content marker.txt' a.txt")]
    [InlineData("Select-String -Pattern '$(Set-Content marker.txt x)' a.txt")]
    [InlineData("Select-String -Pattern '--% ; Set-Content marker.txt x' a.txt")]
    [InlineData("Select-String -Pattern '& Set-Content marker.txt x' -- a.txt")]
    public async Task Build_PlainRead_PatternTextRunsNoSecondCommandInPowerShell(string commandLine)
    {
        string pattern = Allow("Read").Single(rule => rule.Contains("Select-String", StringComparison.Ordinal))["command(regex:".Length..^1];
        File.WriteAllText(Path.Combine(_root, "a.txt"), "a line\n");
        ProcessStartInfo startInfo = new("pwsh") { WorkingDirectory = _root };
        startInfo.ArgumentList.Add("-NoProfile");
        startInfo.ArgumentList.Add("-Command");
        startInfo.ArgumentList.Add(commandLine);

        using Process process = Process.Start(startInfo)!;
        await process.WaitForExitAsync();

        Assert.Matches($"^(?:{pattern})$", commandLine);
        Assert.False(File.Exists(Path.Combine(_root, "marker.txt")));
    }

    [Theory]
    [InlineData("Read")]
    [InlineData("Read({worktree}/**)")]
    [InlineData("Write({jobFolder}/spec.md)")]
    [InlineData("Edit({worktree}/src/**)")]
    [InlineData("Write({jobFolder}/round-*/review.md)")]
    [InlineData("Bash(git -C {worktree} show:*)")]
    [InlineData("mcp__tracker__get_issue")]
    public void FindAllowProblem_RuleAgyCanEnforce_HasNoProblem(string rule)
    {
        Assert.Null(AntigravityRules.FindAllowProblem(rule));
    }

    [Theory]
    [InlineData("Glob", "'Glob'")]
    [InlineData("PowerShell(Get-Date)", "'PowerShell'")]
    [InlineData("mcp__tracker__get_issue(42)", "arguments")]
    [InlineData("Write({worktree}/src/*.cs)", "file name")]
    [InlineData("Read(~/notes.md)", "'~'")]
    [InlineData("Read(src/a.txt:stream)", "only after a drive letter")]
    [InlineData("Read(", "one tool name")]
    public void FindAllowProblem_RuleAgyCannotEnforce_NamesTheReason(string rule, string reason)
    {
        Assert.Contains(reason, AntigravityRules.FindAllowProblem(rule), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Read(secrets/**)", false)]
    [InlineData("Read(C:/factory/shared/keys.txt)", false)]
    [InlineData("Write(src/generated/**)", true)]
    [InlineData("Bash(git push:*)", true)]
    public void Build_PlainReadWithDenyRule_DropsTheReadCommandsOnlyForAReadPathDeny(string denyRule, bool keepsCommands)
    {
        IReadOnlyList<string> allow = AntigravityRules.Build(CreateRequest(["Read"], denyRules: [denyRule]), StartFolder).Allow;

        Assert.Equal("read_file(*)", allow[0]);
        Assert.Equal(keepsCommands ? 3 : 0, allow.Count(rule => rule.StartsWith("command(", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData("Write({jobFolder}/round-*/verify.md)", "write_file({jobFolder}/round-1/verify.md)", "write_file({jobFolder}/round-2/verify.md)")]
    [InlineData("Read({jobFolder}/round-?/**)", "read_file({jobFolder}/round-1)", "read_file({jobFolder}/round-2)")]
    [InlineData("Read({jobFolder}/ROUND-*/attempt-*/**)", "read_file({jobFolder}/round-1/attempt-1)")]
    [InlineData("Write({jobFolder}/step-*/verify.md)")]
    public void Build_FolderWildcard_ExpandsAgainstTheFoldersThatExist(string rule, params string[] expected)
    {
        string jobFolder = RunRules.ToForwardSlashes(_treeJobFolder);

        IReadOnlyList<string> allow = AntigravityRules.Build(CreateTreeRequest([rule]), StartFolder).Allow;

        Assert.Equal(expected.Select(line => line.Replace("{jobFolder}", jobFolder, StringComparison.Ordinal)), allow);
    }

    [Fact]
    public void Build_EveryAllowRuleOfTheTextFileClient_GivesAnAgyRule()
    {
        using JsonDocument client = JsonDocument.Parse(File.ReadAllText(Path.Combine(TestRepo.FindClientFolder(), "client.json")));
        List<string> rules = [.. client.RootElement.GetProperty("allowLists").EnumerateObject().SelectMany(role => role.Value.EnumerateArray()).Select(rule => rule.GetString()!).Distinct()];

        List<string> untranslated = [.. rules.Where(rule => AntigravityRules.Build(CreateTreeRequest([rule]), StartFolder).Allow.Count == 0)];

        Assert.NotEmpty(rules);
        Assert.Empty(untranslated);
    }

    [Theory]
    [InlineData("PowerShell(dotnet test)", "'PowerShell'")]
    [InlineData("Glob", "'Glob'")]
    [InlineData("Grep", "'Grep'")]
    [InlineData("WebFetch", "'WebFetch'")]
    [InlineData("WebSearch", "'WebSearch'")]
    [InlineData("Skill(review)", "'Skill'")]
    [InlineData("TodoWrite", "'TodoWrite'")]
    [InlineData("mcp__tracker__get_issue(42)", "arguments")]
    [InlineData("Read(~/notes.md)", "'~'")]
    [InlineData("Read(//server/share/notes.md)", "network path")]
    [InlineData("Read(../secrets.md)", "'..'")]
    [InlineData("Write({worktree}/src/*)", "'/**'")]
    [InlineData("Write({worktree}/src/*.cs)", "file name")]
    [InlineData("Read({worktree}/src/app?.cs)", "file name")]
    [InlineData("Write({worktree}/**/notes.md)", "inside a path")]
    [InlineData("Read(C:secrets/**)", "'/' after the colon")]
    [InlineData("Write(C:notes.md)", "'/' after the colon")]
    [InlineData("Read(C:)", "'/' after the colon")]
    [InlineData("Read(src/a.txt:stream)", "only after a drive letter")]
    [InlineData("Write(C:/factory/a.txt:stream)", "only after a drive letter")]
    [InlineData("Read(Env:/PATH)", "only after a drive letter")]
    [InlineData("Bash(*)", "every shell command")]
    [InlineData("Write({jobFolder}/**)", "job.json")]
    public void Build_RuleAgyCannotEnforce_IsRefusedWithItsReason(string rule, string reason)
    {
        ArgumentException refusal = Assert.Throws<ArgumentException>(() => Allow(rule));

        Assert.Contains("is refused", refusal.Message, StringComparison.Ordinal);
        Assert.Contains(reason, refusal.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Read", "read_file(*)", "command(regex:Get-ChildItem( .*)?)", "command(regex:Get-Content( .*)?)", "command(regex:Select-String( .*)?)")]
    [InlineData("Write", "write_file(*)")]
    [InlineData("Edit", "write_file(*)")]
    [InlineData("Read(secrets/**)", "read_file(C:/factory/client/secrets)")]
    [InlineData("Read(./config/local.json)", "read_file(C:/factory/client/config/local.json)")]
    [InlineData(@"Read(C:\factory\shared\keys.txt)", "read_file(C:/factory/shared/keys.txt)")]
    [InlineData("Write(src/generated/**)", "write_file(C:/factory/client/src/generated)")]
    [InlineData("Edit(C:/factory/client/client.json)", "write_file(C:/factory/client/client.json)")]
    [InlineData("Bash", "command(*)")]
    [InlineData("Bash(git push:*)", "command(regex:git push( .*)?)")]
    [InlineData("Bash(rm *)", "command(regex:rm .*)")]
    [InlineData("Bash(dotnet test * --no-build)", "command(regex:dotnet test .* --no-build)")]
    [InlineData("Bash(git reset --hard)", "command(regex:git reset --hard)")]
    [InlineData("Bash(curl https://example.com/a.sh)", @"command(regex:curl https://example\.com/a\.sh)")]
    [InlineData("mcp__tracker__delete_issue", "mcp(tracker/delete_issue)")]
    [InlineData("mcp__tracker", "mcp(tracker/*)")]
    public void Build_DenyRule_GivesItsAgyRulesAfterTheStartFolderDeny(string rule, params string[] expected)
    {
        Assert.Null(AntigravityRules.FindDenyProblem(rule));
        Assert.Equal([StartFolderDeny, .. expected], AntigravityRules.Build(CreateRequest(["Read"], denyRules: [rule]), StartFolder).Deny);
    }

    [Theory]
    [InlineData("git push", true)]
    [InlineData("git push --force origin main", true)]
    [InlineData("git push origin $(Get-Content x)", true)]
    [InlineData("git pushx", false)]
    [InlineData("git status", false)]
    public void Build_DenyPrefixRule_MatchesTheCommandWithAnyArguments(string commandLine, bool matches)
    {
        string rule = AntigravityRules.Build(CreateRequest(["Read"], denyRules: ["Bash(git push:*)"]), StartFolder).Deny[^1];
        string pattern = rule["command(regex:".Length..^1];

        Assert.Equal(matches, Regex.IsMatch(commandLine, $"^(?:{pattern})$"));
    }

    [Theory]
    [InlineData("Read(src/*.cs)", "no other wildcard")]
    [InlineData("Read(src/app?.cs)", "no other wildcard")]
    [InlineData("Write(src/*)", "no other wildcard")]
    [InlineData("Read(jobs/*/secrets.md)", "no other wildcard")]
    [InlineData("Read(jobs/round-?/**)", "no other wildcard")]
    [InlineData("Edit(src/**/notes.md)", "no other wildcard")]
    [InlineData("Read(~/notes.md)", "'~'")]
    [InlineData("Read(//server/share/notes.md)", "network path")]
    [InlineData("Write(../secrets.md)", "'..'")]
    [InlineData("Read(C:secrets/**)", "'/' after the colon")]
    [InlineData(@"Edit(C:secrets\keys.txt)", "'/' after the colon")]
    [InlineData("Read(src/a.txt:stream)", "only after a drive letter")]
    [InlineData("Edit(C:/factory/a.txt:stream)", "only after a drive letter")]
    [InlineData("Read(", "one tool name")]
    [InlineData("Read)x(", "one tool name")]
    [InlineData("Read(a))", "one tool name")]
    [InlineData("mcp__tracker__get_issue(42)", "arguments")]
    [InlineData("mcp____get_issue", "name a server")]
    [InlineData("PowerShell(Remove-Item x)", "'PowerShell'")]
    [InlineData("Glob", "'Glob'")]
    [InlineData("Grep", "'Grep'")]
    [InlineData("WebFetch", "'WebFetch'")]
    [InlineData("WebSearch", "'WebSearch'")]
    [InlineData("Skill(review)", "'Skill'")]
    [InlineData("TodoWrite", "'TodoWrite'")]
    public void FindDenyProblem_RuleAgyCannotEnforce_IsRefusedAtLoadAndBeforeTheStart(string rule, string reason)
    {
        string? problem = AntigravityRules.FindDenyProblem(rule);
        ArgumentException refusal = Assert.Throws<ArgumentException>(() => AntigravityRules.Build(CreateRequest(["Read"], denyRules: [rule]), StartFolder));

        Assert.Contains(reason, problem, StringComparison.Ordinal);
        Assert.Contains($"Deny rule '{rule}' is refused", refusal.Message, StringComparison.Ordinal);
        Assert.Contains(reason, refusal.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Build_SubstDrivePath_GivesItsRealPath()
    {
        static string? Targets(string drive) => drive switch
        {
            "W:" => @"\??\D:\User\Work",
            _ => null,
        };

        AntigravityPermissions permissions = AntigravityRules.Build(CreateRequest(["Read(W:/shared/**)"], denyRules: [@"Read(W:\shared\keys.txt)"]), StartFolder, Targets);

        Assert.Equal(["read_file(D:/User/Work/shared)"], permissions.Allow);
        Assert.Equal([StartFolderDeny, "read_file(D:/User/Work/shared/keys.txt)"], permissions.Deny);
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public void Build_FolderWildcardUnderAFolderItCannotList_IsRefusedWithTheRule()
    {
        DirectoryInfo locked = Directory.CreateDirectory(Path.Combine(_treeJobFolder, "locked"));
        FileSystemAccessRule denyListing = new(WindowsIdentity.GetCurrent().User!, FileSystemRights.ListDirectory, AccessControlType.Deny);
        DirectorySecurity security = locked.GetAccessControl();
        security.AddAccessRule(denyListing);
        locked.SetAccessControl(security);
        try
        {
            ArgumentException refusal = Assert.Throws<ArgumentException>(() => AntigravityRules.Build(CreateTreeRequest(["Read({jobFolder}/locked/round-*/**)"]), StartFolder));

            Assert.Contains($"Allow rule 'Read({RunRules.ToForwardSlashes(_treeJobFolder)}/locked/round-*/**)' is refused", refusal.Message, StringComparison.Ordinal);
            Assert.Contains("cannot list", refusal.Message, StringComparison.Ordinal);
        }
        finally
        {
            security.RemoveAccessRule(denyListing);
            locked.SetAccessControl(security);
        }
    }

    [Fact]
    public void Build_NoDenyRule_StillDeniesWritesToTheStartFolder()
    {
        AntigravityPermissions permissions = AntigravityRules.Build(CreateRequest(["Read"]), @"C:\factory\start\");

        Assert.Equal([StartFolderDeny], permissions.Deny);
    }
}
