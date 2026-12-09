namespace Addor.Core.ClaudeCode;

/// <summary>
/// Opens a terminal window at a target directory and starts a new Claude Code session.
/// </summary>
public interface IClaudeSessionLauncher
{
    ClaudeLaunchResult Launch(ClaudeLaunchRequest request);
}
