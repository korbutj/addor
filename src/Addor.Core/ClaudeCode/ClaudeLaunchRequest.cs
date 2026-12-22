using Addor.Core.Configuration;

namespace Addor.Core.ClaudeCode;

/// <summary>
/// Parameters for launching a new coding agent CLI session (Claude Code or Codex) in a terminal window.
/// </summary>
public sealed record ClaudeLaunchRequest(
    string WorkingDirectory,
    string Prompt,
    ClaudeTerminalPreference TerminalPreference = ClaudeTerminalPreference.Auto,
    string? ClaudeCliCommand = null,
    RetargetAgent Agent = RetargetAgent.Claude,
    string? Model = null,
    string? PermissionMode = null);
