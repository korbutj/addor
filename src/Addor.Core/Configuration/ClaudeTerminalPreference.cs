namespace Addor.Core.Configuration;

/// <summary>
/// Preferred terminal host for launching Claude Code sessions.
/// </summary>
public enum ClaudeTerminalPreference
{
    Auto = 0,
    WindowsTerminal = 1,
    PowerShell = 2,
    Cmd = 3
}
