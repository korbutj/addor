using Addor.Core.Configuration;

namespace Addor.Core.ClaudeCode;

/// <summary>
/// Parameters for launching a new Claude Code CLI session in a terminal window.
/// </summary>
public sealed record ClaudeLaunchRequest(
    string WorkingDirectory,
    string Prompt,
    ClaudeTerminalPreference TerminalPreference = ClaudeTerminalPreference.Auto,
    string ClaudeCliCommand = AppConfig.DefaultClaudeCliCommand);
