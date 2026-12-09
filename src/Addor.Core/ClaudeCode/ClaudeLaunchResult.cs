namespace Addor.Core.ClaudeCode;

/// <summary>
/// Result of attempting to launch a Claude Code terminal session.
/// </summary>
public sealed record ClaudeLaunchResult(
    bool Succeeded,
    string? LaunchedTerminal,
    string? ErrorMessage)
{
    public static ClaudeLaunchResult Success(string launchedTerminal) =>
        new(true, launchedTerminal, null);

    public static ClaudeLaunchResult Failure(string errorMessage) =>
        new(false, null, errorMessage);
}
