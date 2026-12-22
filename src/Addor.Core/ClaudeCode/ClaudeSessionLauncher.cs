using System.Diagnostics;
using System.IO;
using System.Text;
using Addor.Core.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Addor.Core.ClaudeCode;

/// <summary>
/// Launches a new terminal window at a target directory and starts an interactive Claude Code CLI session.
/// </summary>
public sealed class ClaudeSessionLauncher : IClaudeSessionLauncher
{
    private const string WindowsTerminalExe = "wt.exe";
    private const string PowerShellCoreExe = "pwsh.exe";
    private const string WindowsPowerShellExe = "powershell.exe";
    private const string CmdExe = "cmd.exe";

    private static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    private readonly ITerminalProcessStarter _processStarter;
    private readonly ILogger<ClaudeSessionLauncher> _logger;
    private readonly string _promptTempDirectory;

    public ClaudeSessionLauncher(
        ITerminalProcessStarter processStarter,
        ILogger<ClaudeSessionLauncher>? logger = null,
        string? promptTempDirectory = null)
    {
        ArgumentNullException.ThrowIfNull(processStarter);
        _processStarter = processStarter;
        _logger = logger ?? NullLogger<ClaudeSessionLauncher>.Instance;
        _promptTempDirectory = string.IsNullOrWhiteSpace(promptTempDirectory)
            ? Path.Combine(Path.GetTempPath(), "addor-claude-prompts")
            : promptTempDirectory;
    }

    public ClaudeLaunchResult Launch(ClaudeLaunchRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        var workingDirectory = (request.WorkingDirectory ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(workingDirectory))
        {
            return ClaudeLaunchResult.Failure("Target working directory is required.");
        }

        if (!_processStarter.DirectoryExists(workingDirectory))
        {
            _logger.LogWarning(
                "Cannot launch Claude Code session because working directory does not exist: {WorkingDirectory}",
                workingDirectory);
            return ClaudeLaunchResult.Failure($"Target directory does not exist: {workingDirectory}");
        }

        var cliCommand = string.IsNullOrWhiteSpace(request.ClaudeCliCommand)
            ? (request.Agent == RetargetAgent.Codex
                ? AppConfig.DefaultCodexCliCommand
                : AppConfig.DefaultClaudeCliCommand)
            : request.ClaudeCliCommand.Trim();
        var model = string.IsNullOrWhiteSpace(request.Model) ? null : request.Model.Trim();
        var permissionMode = request.Agent == RetargetAgent.Claude && !string.IsNullOrWhiteSpace(request.PermissionMode)
            ? request.PermissionMode.Trim()
            : null;

        var terminalExe = ResolveTerminalExecutable(request.TerminalPreference, out var resolveError);
        if (terminalExe is null)
        {
            _logger.LogWarning("Failed to resolve terminal executable for preference {Preference}: {Error}",
                request.TerminalPreference,
                resolveError);
            return ClaudeLaunchResult.Failure(resolveError!);
        }

        string? tempPromptFile = null;
        string? encodedCommand = null;
        var hasPrompt = !string.IsNullOrWhiteSpace(request.Prompt);
        if (hasPrompt)
        {
            tempPromptFile = WritePromptTempFile(request.Prompt);
            var bootstrapScript = BuildPowerShellBootstrapScript(tempPromptFile, cliCommand, request.Agent, model, permissionMode);
            encodedCommand = Convert.ToBase64String(Encoding.Unicode.GetBytes(bootstrapScript));
        }

        var arguments = BuildTerminalArguments(
            terminalExe,
            workingDirectory,
            cliCommand,
            request.Agent,
            model,
            permissionMode,
            hasPrompt ? request.Prompt : null,
            encodedCommand);

        var startInfo = new ProcessStartInfo
        {
            FileName = terminalExe,
            Arguments = arguments,
            WorkingDirectory = workingDirectory,
            UseShellExecute = true
        };

        _logger.LogInformation(
            "Launching {Agent} session via {Terminal} in {WorkingDirectory} (hasPrompt={HasPrompt}, model={Model}, permissionMode={PermissionMode}).",
            request.Agent,
            terminalExe,
            workingDirectory,
            hasPrompt,
            model ?? "(default)",
            permissionMode ?? "(default)");

        if (!_processStarter.TryStart(startInfo, out var startError))
        {
            CleanupTempFile(tempPromptFile);
            var message = string.IsNullOrWhiteSpace(startError)
                ? $"Failed to start '{terminalExe}'."
                : $"Failed to start '{terminalExe}': {startError}";
            _logger.LogWarning("Claude Code launch failed: {Message}", message);
            return ClaudeLaunchResult.Failure(message);
        }

        return ClaudeLaunchResult.Success(terminalExe);
    }

    private string? ResolveTerminalExecutable(ClaudeTerminalPreference preference, out string? errorMessage)
    {
        switch (preference)
        {
            case ClaudeTerminalPreference.Auto:
                if (_processStarter.ExecutableExists(WindowsTerminalExe))
                {
                    errorMessage = null;
                    return WindowsTerminalExe;
                }
                if (_processStarter.ExecutableExists(PowerShellCoreExe))
                {
                    errorMessage = null;
                    return PowerShellCoreExe;
                }
                if (_processStarter.ExecutableExists(WindowsPowerShellExe))
                {
                    errorMessage = null;
                    return WindowsPowerShellExe;
                }
                if (_processStarter.ExecutableExists(CmdExe))
                {
                    errorMessage = null;
                    return CmdExe;
                }

                errorMessage = "No supported terminal executable (wt.exe, pwsh.exe, powershell.exe, or cmd.exe) was found on PATH.";
                return null;

            case ClaudeTerminalPreference.WindowsTerminal:
                if (_processStarter.ExecutableExists(WindowsTerminalExe))
                {
                    errorMessage = null;
                    return WindowsTerminalExe;
                }

                errorMessage = "Windows Terminal (wt.exe) was not found on PATH.";
                return null;

            case ClaudeTerminalPreference.PowerShell:
                if (_processStarter.ExecutableExists(PowerShellCoreExe))
                {
                    errorMessage = null;
                    return PowerShellCoreExe;
                }
                if (_processStarter.ExecutableExists(WindowsPowerShellExe))
                {
                    errorMessage = null;
                    return WindowsPowerShellExe;
                }

                errorMessage = "PowerShell (pwsh.exe or powershell.exe) was not found on PATH.";
                return null;

            case ClaudeTerminalPreference.Cmd:
                if (_processStarter.ExecutableExists(CmdExe))
                {
                    errorMessage = null;
                    return CmdExe;
                }

                errorMessage = "Command Prompt (cmd.exe) was not found on PATH.";
                return null;

            default:
                errorMessage = $"Unsupported terminal preference '{preference}'.";
                return null;
        }
    }

    private string? ResolvePowerShellExecutable()
    {
        if (_processStarter.ExecutableExists(PowerShellCoreExe))
        {
            return PowerShellCoreExe;
        }

        if (_processStarter.ExecutableExists(WindowsPowerShellExe))
        {
            return WindowsPowerShellExe;
        }

        return null;
    }

    private string BuildTerminalArguments(
        string terminalExe,
        string workingDirectory,
        string cliCommand,
        RetargetAgent agent,
        string? model,
        string? permissionMode,
        string? prompt,
        string? encodedCommand)
    {
        var psExe = ResolvePowerShellExecutable();

        if (string.Equals(terminalExe, WindowsTerminalExe, StringComparison.OrdinalIgnoreCase))
        {
            var quotedDir = QuoteWindowsArg(workingDirectory);
            if (psExe is not null)
            {
                var psArgs = BuildPowerShellArguments(cliCommand, agent, model, permissionMode, encodedCommand, includeNoExit: true);
                return $"-w new -d {quotedDir} {psExe} {psArgs}";
            }

            var cmdArgs = BuildCmdArguments(cliCommand, agent, model, permissionMode, prompt, psExe: null, encodedCommand: null);
            return $"-w new -d {quotedDir} {CmdExe} {cmdArgs}";
        }

        if (string.Equals(terminalExe, PowerShellCoreExe, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(terminalExe, WindowsPowerShellExe, StringComparison.OrdinalIgnoreCase))
        {
            return BuildPowerShellArguments(cliCommand, agent, model, permissionMode, encodedCommand, includeNoExit: true);
        }

        return BuildCmdArguments(cliCommand, agent, model, permissionMode, prompt, psExe, encodedCommand);
    }

    private static string BuildPowerShellArguments(
        string cliCommand,
        RetargetAgent agent,
        string? model,
        string? permissionMode,
        string? encodedCommand,
        bool includeNoExit)
    {
        var noExitFlag = includeNoExit ? "-NoExit " : string.Empty;
        if (!string.IsNullOrWhiteSpace(encodedCommand))
        {
            return $"{noExitFlag}-NoProfile -EncodedCommand {encodedCommand}";
        }

        var optionArgs = BuildPowerShellOptionArgs(agent, model, permissionMode);
        var interactiveCommand = $"& '{EscapePowerShellSingleQuoted(cliCommand)}'{optionArgs}";
        var encodedInteractive = Convert.ToBase64String(Encoding.Unicode.GetBytes(interactiveCommand));
        return $"{noExitFlag}-NoProfile -EncodedCommand {encodedInteractive}";
    }

    private static string BuildCmdArguments(
        string cliCommand,
        RetargetAgent agent,
        string? model,
        string? permissionMode,
        string? prompt,
        string? psExe,
        string? encodedCommand)
    {
        if (!string.IsNullOrWhiteSpace(encodedCommand) && psExe is not null)
        {
            var psArgs = BuildPowerShellArguments(cliCommand, agent, model, permissionMode, encodedCommand, includeNoExit: false);
            return $"/k {psExe} {psArgs}";
        }

        var modelFlag = GetModelFlag(agent);
        var modelPart = !string.IsNullOrWhiteSpace(model)
            ? $" {modelFlag} {QuoteWindowsArg(model)}"
            : string.Empty;
        var permissionPart = agent == RetargetAgent.Claude && !string.IsNullOrWhiteSpace(permissionMode)
            ? $" --permission-mode {QuoteWindowsArg(permissionMode)}"
            : string.Empty;

        if (string.IsNullOrWhiteSpace(prompt))
        {
            return $"/k {QuoteWindowsArg(cliCommand)}{modelPart}{permissionPart}";
        }

        var singleLinePrompt = prompt.Replace("\r\n", " ").Replace('\n', ' ').Replace('\r', ' ');
        return $"/k {QuoteWindowsArg(cliCommand)}{modelPart}{permissionPart} {QuoteWindowsArg(singleLinePrompt)}";
    }

    private string WritePromptTempFile(string prompt)
    {
        Directory.CreateDirectory(_promptTempDirectory);
        var path = Path.Combine(_promptTempDirectory, $"prompt-{Guid.NewGuid():N}.txt");
        File.WriteAllText(path, prompt, Utf8NoBom);
        return path;
    }

    private static string BuildPowerShellBootstrapScript(
        string tempPromptFile,
        string cliCommand,
        RetargetAgent agent,
        string? model,
        string? permissionMode)
    {
        var escapedFile = EscapePowerShellSingleQuoted(tempPromptFile);
        var escapedCli = EscapePowerShellSingleQuoted(cliCommand);
        var optionArgs = BuildPowerShellOptionArgs(agent, model, permissionMode);
        return string.Join(
            "\n",
            $"$p = Get-Content -LiteralPath '{escapedFile}' -Raw -Encoding UTF8",
            $"Remove-Item -LiteralPath '{escapedFile}' -ErrorAction SilentlyContinue",
            $"& '{escapedCli}'{optionArgs} $p");
    }

    private static string BuildPowerShellOptionArgs(RetargetAgent agent, string? model, string? permissionMode)
    {
        var sb = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(model))
        {
            var flag = GetModelFlag(agent);
            sb.Append($" '{flag}' '{EscapePowerShellSingleQuoted(model)}'");
        }

        if (agent == RetargetAgent.Claude && !string.IsNullOrWhiteSpace(permissionMode))
        {
            sb.Append($" '--permission-mode' '{EscapePowerShellSingleQuoted(permissionMode)}'");
        }

        return sb.ToString();
    }

    private static string GetModelFlag(RetargetAgent agent) => agent switch
    {
        RetargetAgent.Codex => "-m",
        _ => "--model"
    };

    private static string EscapePowerShellSingleQuoted(string value) =>
        value.Replace("'", "''");

    private static string QuoteWindowsArg(string value)
    {
        var escaped = value.Replace("\"", "\\\"");
        if (escaped.EndsWith('\\'))
        {
            escaped += "\\";
        }

        return $"\"{escaped}\"";
    }

    private static void CleanupTempFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // Best-effort cleanup only.
        }
    }
}
