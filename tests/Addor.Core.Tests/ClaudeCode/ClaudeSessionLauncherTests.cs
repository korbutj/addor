using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using Addor.Core.ClaudeCode;
using Addor.Core.Configuration;
using Xunit;

namespace Addor.Core.Tests.ClaudeCode;

public sealed class ClaudeSessionLauncherTests : IDisposable
{
    private readonly string _tempPromptDir = Path.Combine(
        Path.GetTempPath(),
        "AddorClaudeLauncherTests",
        Guid.NewGuid().ToString("N"));

    [Fact]
    public void Launch_WhenWorkingDirectoryIsBlankOrMissing_FailsGracefully()
    {
        var starter = new FakeTerminalProcessStarter { ExistingDirectory = @"C:\repos\addor" };
        var launcher = new ClaudeSessionLauncher(starter, promptTempDirectory: _tempPromptDir);

        var blankResult = launcher.Launch(new ClaudeLaunchRequest("   ", "Fix bug"));
        Assert.False(blankResult.Succeeded);
        Assert.Null(blankResult.LaunchedTerminal);
        Assert.False(string.IsNullOrWhiteSpace(blankResult.ErrorMessage));
        Assert.Empty(starter.StartedProcesses);

        var missingResult = launcher.Launch(new ClaudeLaunchRequest(@"C:\repos\missing", "Fix bug"));
        Assert.False(missingResult.Succeeded);
        Assert.Null(missingResult.LaunchedTerminal);
        Assert.Contains("does not exist", missingResult.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(starter.StartedProcesses);
    }

    [Fact]
    public void Launch_AutoPreference_FollowsTerminalCascade()
    {
        var allAvailable = new FakeTerminalProcessStarter(
            "wt.exe", "pwsh.exe", "powershell.exe", "cmd.exe");
        var launcher1 = new ClaudeSessionLauncher(allAvailable, promptTempDirectory: _tempPromptDir);
        Assert.Equal("wt.exe", launcher1.Launch(new ClaudeLaunchRequest(@"C:\repos\addor", "hi")).LaunchedTerminal);

        var noWt = new FakeTerminalProcessStarter("pwsh.exe", "powershell.exe", "cmd.exe");
        var launcher2 = new ClaudeSessionLauncher(noWt, promptTempDirectory: _tempPromptDir);
        Assert.Equal("pwsh.exe", launcher2.Launch(new ClaudeLaunchRequest(@"C:\repos\addor", "hi")).LaunchedTerminal);

        var onlyWinPs = new FakeTerminalProcessStarter("powershell.exe", "cmd.exe");
        var launcher3 = new ClaudeSessionLauncher(onlyWinPs, promptTempDirectory: _tempPromptDir);
        Assert.Equal("powershell.exe", launcher3.Launch(new ClaudeLaunchRequest(@"C:\repos\addor", "hi")).LaunchedTerminal);

        var onlyCmd = new FakeTerminalProcessStarter("cmd.exe");
        var launcher4 = new ClaudeSessionLauncher(onlyCmd, promptTempDirectory: _tempPromptDir);
        Assert.Equal("cmd.exe", launcher4.Launch(new ClaudeLaunchRequest(@"C:\repos\addor", "hi")).LaunchedTerminal);

        var none = new FakeTerminalProcessStarter();
        var launcher5 = new ClaudeSessionLauncher(none, promptTempDirectory: _tempPromptDir);
        var failResult = launcher5.Launch(new ClaudeLaunchRequest(@"C:\repos\addor", "hi"));
        Assert.False(failResult.Succeeded);
        Assert.Contains("No supported terminal", failResult.ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Launch_ExplicitPreferences_RespectSelectionOrFailWhenMissing()
    {
        var onlyCmd = new FakeTerminalProcessStarter("cmd.exe");
        var launcher = new ClaudeSessionLauncher(onlyCmd, promptTempDirectory: _tempPromptDir);

        var wtMissing = launcher.Launch(new ClaudeLaunchRequest(
            @"C:\repos\addor",
            "hello",
            ClaudeTerminalPreference.WindowsTerminal));
        Assert.False(wtMissing.Succeeded);

        var psMissing = launcher.Launch(new ClaudeLaunchRequest(
            @"C:\repos\addor",
            "hello",
            ClaudeTerminalPreference.PowerShell));
        Assert.False(psMissing.Succeeded);

        var cmdOk = launcher.Launch(new ClaudeLaunchRequest(
            @"C:\repos\addor",
            "hello",
            ClaudeTerminalPreference.Cmd));
        Assert.True(cmdOk.Succeeded);
        Assert.Equal("cmd.exe", cmdOk.LaunchedTerminal);
    }

    [Fact]
    public void Launch_MultiLineSpecialCharacterPrompt_PreservesPromptVerbatimViaEncodedTempFile()
    {
        var starter = new FakeTerminalProcessStarter("wt.exe", "pwsh.exe");
        var launcher = new ClaudeSessionLauncher(starter, promptTempDirectory: _tempPromptDir);

        const string prompt = """
            Investigate PR #42 "Auth & Token Refresh"
            Line 2 with 'single quotes', "double quotes", $env:USERPROFILE, %TEMP%, and `backticks`
            Unicode: café 🚀 — done
            """;

        var result = launcher.Launch(new ClaudeLaunchRequest(
            @"C:\repos\addor",
            prompt,
            ClaudeTerminalPreference.WindowsTerminal,
            ClaudeCliCommand: @"C:\Tools\claude's\claude.cmd"));

        Assert.True(result.Succeeded);
        var started = Assert.Single(starter.StartedProcesses);
        Assert.True(started.UseShellExecute);
        Assert.Equal(@"C:\repos\addor", started.WorkingDirectory);
        Assert.Equal("wt.exe", started.FileName);
        Assert.Contains("-w new -d \"C:\\repos\\addor\" pwsh.exe", started.Arguments, StringComparison.Ordinal);

        var match = Regex.Match(started.Arguments, @"-EncodedCommand\s+([A-Za-z0-9+/=]+)");
        Assert.True(match.Success, $"Expected -EncodedCommand in arguments: {started.Arguments}");

        var decodedScript = Encoding.Unicode.GetString(Convert.FromBase64String(match.Groups[1].Value));
        Assert.Contains("& 'C:\\Tools\\claude''s\\claude.cmd' $p", decodedScript, StringComparison.Ordinal);

        var pathMatch = Regex.Match(decodedScript, @"Get-Content -LiteralPath '([^']+)' -Raw -Encoding UTF8");
        Assert.True(pathMatch.Success, $"Expected temp file path in script: {decodedScript}");

        var tempFile = pathMatch.Groups[1].Value;
        Assert.True(File.Exists(tempFile));
        Assert.Equal(prompt, File.ReadAllText(tempFile, Encoding.UTF8));
    }

    [Fact]
    public void Launch_EmptyPrompt_LaunchesInteractiveClaudeWithoutTempPromptFile()
    {
        var starter = new FakeTerminalProcessStarter("pwsh.exe");
        var launcher = new ClaudeSessionLauncher(starter, promptTempDirectory: _tempPromptDir);

        var result = launcher.Launch(new ClaudeLaunchRequest(
            @"C:\repos\addor",
            "   ",
            ClaudeTerminalPreference.PowerShell,
            ClaudeCliCommand: "claude-custom"));

        Assert.True(result.Succeeded);
        Assert.Equal("pwsh.exe", result.LaunchedTerminal);
        Assert.False(Directory.Exists(_tempPromptDir));

        var started = Assert.Single(starter.StartedProcesses);
        var match = Regex.Match(started.Arguments, @"-EncodedCommand\s+([A-Za-z0-9+/=]+)");
        Assert.True(match.Success);
        var decoded = Encoding.Unicode.GetString(Convert.FromBase64String(match.Groups[1].Value));
        Assert.Equal("& 'claude-custom'", decoded);
    }

    [Fact]
    public void Launch_WhenProcessStartFails_CleansUpTempPromptFileAndReturnsFailure()
    {
        var starter = new FakeTerminalProcessStarter("pwsh.exe")
        {
            ShouldFailStart = true,
            StartError = "Access denied"
        };
        var launcher = new ClaudeSessionLauncher(starter, promptTempDirectory: _tempPromptDir);

        var result = launcher.Launch(new ClaudeLaunchRequest(@"C:\repos\addor", "Fix bug"));

        Assert.False(result.Succeeded);
        Assert.Contains("Access denied", result.ErrorMessage, StringComparison.Ordinal);
        if (Directory.Exists(_tempPromptDir))
        {
            Assert.Empty(Directory.GetFiles(_tempPromptDir));
        }
    }

    [Theory]
    [InlineData(RetargetAgent.Claude, "claude", "claude-opus-5-5", "--model")]
    [InlineData(RetargetAgent.Codex, "codex", "gpt-6.2-sol", "-m")]
    public void Launch_WithAgentAndModel_PassesAgentSpecificModelFlagInPowerShellBootstrap(
        RetargetAgent agent,
        string expectedCli,
        string model,
        string expectedFlag)
    {
        var starter = new FakeTerminalProcessStarter("wt.exe", "pwsh.exe");
        var launcher = new ClaudeSessionLauncher(starter, promptTempDirectory: _tempPromptDir);

        var result = launcher.Launch(new ClaudeLaunchRequest(
            @"C:\repos\addor",
            "Investigate PR #42",
            ClaudeTerminalPreference.WindowsTerminal,
            Agent: agent,
            Model: model));

        Assert.True(result.Succeeded);
        var started = Assert.Single(starter.StartedProcesses);
        var match = Regex.Match(started.Arguments, @"-EncodedCommand\s+([A-Za-z0-9+/=]+)");
        Assert.True(match.Success);

        var decodedScript = Encoding.Unicode.GetString(Convert.FromBase64String(match.Groups[1].Value));
        Assert.Contains($"& '{expectedCli}' '{expectedFlag}' '{model}' $p", decodedScript, StringComparison.Ordinal);
    }

    [Fact]
    public void Launch_CodexWithoutPromptAndWithModel_PassesModelFlagInteractively()
    {
        var starter = new FakeTerminalProcessStarter("pwsh.exe");
        var launcher = new ClaudeSessionLauncher(starter, promptTempDirectory: _tempPromptDir);

        var result = launcher.Launch(new ClaudeLaunchRequest(
            @"C:\repos\addor",
            string.Empty,
            ClaudeTerminalPreference.PowerShell,
            ClaudeCliCommand: "codex-custom",
            Agent: RetargetAgent.Codex,
            Model: "gpt-6.1-terra"));

        Assert.True(result.Succeeded);
        var started = Assert.Single(starter.StartedProcesses);
        var match = Regex.Match(started.Arguments, @"-EncodedCommand\s+([A-Za-z0-9+/=]+)");
        Assert.True(match.Success);

        var decoded = Encoding.Unicode.GetString(Convert.FromBase64String(match.Groups[1].Value));
        Assert.Equal("& 'codex-custom' '-m' 'gpt-6.1-terra'", decoded);
    }

    [Fact]
    public void Launch_CmdFallbackWithoutPowerShell_PassesAgentModelFlagAndOmitsWhenBlank()
    {
        var starter = new FakeTerminalProcessStarter("cmd.exe");
        var launcher = new ClaudeSessionLauncher(starter, promptTempDirectory: _tempPromptDir);

        var codexWithModel = launcher.Launch(new ClaudeLaunchRequest(
            @"C:\repos\addor",
            "Fix bug",
            ClaudeTerminalPreference.Cmd,
            Agent: RetargetAgent.Codex,
            Model: "gpt-6-luna"));
        Assert.True(codexWithModel.Succeeded);
        Assert.Equal("/k \"codex\" -m \"gpt-6-luna\" \"Fix bug\"", starter.StartedProcesses[0].Arguments);

        var claudeWithoutModel = launcher.Launch(new ClaudeLaunchRequest(
            @"C:\repos\addor",
            "Fix bug",
            ClaudeTerminalPreference.Cmd,
            Agent: RetargetAgent.Claude,
            Model: "   "));
        Assert.True(claudeWithoutModel.Succeeded);
        Assert.Equal("/k \"claude\" \"Fix bug\"", starter.StartedProcesses[1].Arguments);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempPromptDir))
        {
            Directory.Delete(_tempPromptDir, recursive: true);
        }
    }

    private sealed class FakeTerminalProcessStarter : ITerminalProcessStarter
    {
        private readonly HashSet<string> _executables;

        public FakeTerminalProcessStarter(params string[] executables)
        {
            _executables = new HashSet<string>(executables, StringComparer.OrdinalIgnoreCase);
        }

        public string ExistingDirectory { get; init; } = @"C:\repos\addor";

        public bool ShouldFailStart { get; init; }

        public string? StartError { get; init; }

        public List<ProcessStartInfo> StartedProcesses { get; } = [];

        public bool DirectoryExists(string path) =>
            string.Equals(path, ExistingDirectory, StringComparison.OrdinalIgnoreCase);

        public bool ExecutableExists(string executableName) =>
            _executables.Contains(executableName);

        public bool TryStart(ProcessStartInfo startInfo, out string? errorMessage)
        {
            if (ShouldFailStart)
            {
                errorMessage = StartError ?? "Start failed";
                return false;
            }

            StartedProcesses.Add(startInfo);
            errorMessage = null;
            return true;
        }
    }
}
