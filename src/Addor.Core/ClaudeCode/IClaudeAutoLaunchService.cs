using Addor.Core.Notifications;

namespace Addor.Core.ClaudeCode;

/// <summary>
/// Outcome status for an automatic Claude Code launch attempt.
/// </summary>
public enum ClaudeAutoLaunchStatus
{
    Launched,
    SkippedDisabled,
    SkippedIneligible,
    SkippedDuplicate,
    SkippedUnmappedRepository,
    SkippedMissingDirectory,
    SuggestionFailed,
    LaunchFailed
}

/// <summary>
/// Result produced by <see cref="IClaudeAutoLaunchService.TryAutoLaunchAsync"/>.
/// </summary>
public sealed record ClaudeAutoLaunchResult(
    ClaudeAutoLaunchStatus Status,
    string? WorkingDirectory = null,
    string? Model = null,
    string? LaunchedTerminal = null,
    string? Detail = null)
{
    public bool Launched => Status == ClaudeAutoLaunchStatus.Launched;
}

/// <summary>
/// Orchestrates prompt suggestion, model-tier resolution, repository mapping,
/// and visible Claude Code terminal launching for eligible notifications.
/// </summary>
public interface IClaudeAutoLaunchService
{
    Task<ClaudeAutoLaunchResult> TryAutoLaunchAsync(
        MentionNotification notification,
        CancellationToken cancellationToken = default);
}
