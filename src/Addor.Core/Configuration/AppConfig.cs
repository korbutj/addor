using Addor.Core.Notifications;

namespace Addor.Core.Configuration;

/// <summary>
/// Strongly-typed application configuration persisted locally as JSON.
/// </summary>
public sealed record AppConfig
{
    public const int MinPollIntervalSeconds = 15;
    public const int MaxPollIntervalSeconds = 3600;
    public const int DefaultPollIntervalSeconds = 60;
    public const string DefaultTriageEndpointUrl = "http://localhost:11434/v1";
    public const string DefaultTriageModelName = "qwen2.5:7b";
    public const int MinTriageTimeoutSeconds = 2;
    public const int MaxTriageTimeoutSeconds = 60;
    public const int DefaultTriageTimeoutSeconds = 8;
    public const string DefaultClaudeCliCommand = "claude";

    public string OrganizationUrl { get; init; } = string.Empty;

    public string? AzureTenant { get; init; }

    public IReadOnlyList<string> Projects { get; init; } = [];

    public int PollIntervalSeconds { get; init; } = DefaultPollIntervalSeconds;

    public bool SoundEnabled { get; init; } = true;

    public string? CustomSoundPath { get; init; }

    public NotificationMode NotificationMode { get; init; } = NotificationMode.Banner;

    public bool StartWithWindows { get; init; } = false;

    public bool AlertOnNewReviewerAssignment { get; init; } = true;

    public bool AlertOnReviewerRemovalOrStatusChange { get; init; } = true;

    public bool AlertOnOwnedPrComments { get; init; } = true;

    public bool AlertOnWorkItemAssignedToMe { get; init; } = true;

    public bool AlertOnWorkItemReassignedAway { get; init; } = true;

    public ThemeMode ThemeMode { get; init; } = ThemeMode.System;

    public bool TriageEnabled { get; init; } = false;

    public string TriageEndpointUrl { get; init; } = DefaultTriageEndpointUrl;

    public string TriageModelName { get; init; } = DefaultTriageModelName;

    public int TriageTimeoutSeconds { get; init; } = DefaultTriageTimeoutSeconds;

    public NotificationTriageCategory TriageFallbackCategory { get; init; } = NotificationTriageCategory.H00man;

    public IReadOnlyList<RepositoryMapping> RepositoryMappings { get; init; } = [];

    public ClaudeTerminalPreference ClaudeTerminalPreference { get; init; } = ClaudeTerminalPreference.Auto;

    public string ClaudeCliCommand { get; init; } = DefaultClaudeCliCommand;

    /// <summary>
    /// Creates a new <see cref="AppConfig"/> instance populated with default values.
    /// </summary>
    public static AppConfig CreateDefault() => new();

    public bool Equals(AppConfig? other)
    {
        if (ReferenceEquals(this, other))
        {
            return true;
        }

        if (other is null)
        {
            return false;
        }

        return string.Equals(OrganizationUrl, other.OrganizationUrl, StringComparison.Ordinal)
            && string.Equals(AzureTenant, other.AzureTenant, StringComparison.Ordinal)
            && Projects.SequenceEqual(other.Projects, StringComparer.Ordinal)
            && PollIntervalSeconds == other.PollIntervalSeconds
            && SoundEnabled == other.SoundEnabled
            && string.Equals(CustomSoundPath, other.CustomSoundPath, StringComparison.Ordinal)
            && NotificationMode == other.NotificationMode
            && StartWithWindows == other.StartWithWindows
            && AlertOnNewReviewerAssignment == other.AlertOnNewReviewerAssignment
            && AlertOnReviewerRemovalOrStatusChange == other.AlertOnReviewerRemovalOrStatusChange
            && AlertOnOwnedPrComments == other.AlertOnOwnedPrComments
            && AlertOnWorkItemAssignedToMe == other.AlertOnWorkItemAssignedToMe
            && AlertOnWorkItemReassignedAway == other.AlertOnWorkItemReassignedAway
            && ThemeMode == other.ThemeMode
            && TriageEnabled == other.TriageEnabled
            && string.Equals(TriageEndpointUrl, other.TriageEndpointUrl, StringComparison.Ordinal)
            && string.Equals(TriageModelName, other.TriageModelName, StringComparison.Ordinal)
            && TriageTimeoutSeconds == other.TriageTimeoutSeconds
            && TriageFallbackCategory == other.TriageFallbackCategory
            && RepositoryMappings.SequenceEqual(other.RepositoryMappings)
            && ClaudeTerminalPreference == other.ClaudeTerminalPreference
            && string.Equals(ClaudeCliCommand, other.ClaudeCliCommand, StringComparison.Ordinal);
    }

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(OrganizationUrl, StringComparer.Ordinal);
        hash.Add(AzureTenant, StringComparer.Ordinal);
        hash.Add(Projects.Count);
        foreach (var project in Projects)
        {
            hash.Add(project, StringComparer.Ordinal);
        }
        hash.Add(PollIntervalSeconds);
        hash.Add(SoundEnabled);
        hash.Add(CustomSoundPath, StringComparer.Ordinal);
        hash.Add(NotificationMode);
        hash.Add(StartWithWindows);
        hash.Add(AlertOnNewReviewerAssignment);
        hash.Add(AlertOnReviewerRemovalOrStatusChange);
        hash.Add(AlertOnOwnedPrComments);
        hash.Add(AlertOnWorkItemAssignedToMe);
        hash.Add(AlertOnWorkItemReassignedAway);
        hash.Add(ThemeMode);
        hash.Add(TriageEnabled);
        hash.Add(TriageEndpointUrl, StringComparer.Ordinal);
        hash.Add(TriageModelName, StringComparer.Ordinal);
        hash.Add(TriageTimeoutSeconds);
        hash.Add(TriageFallbackCategory);
        hash.Add(RepositoryMappings.Count);
        foreach (var mapping in RepositoryMappings)
        {
            hash.Add(mapping);
        }
        hash.Add(ClaudeTerminalPreference);
        hash.Add(ClaudeCliCommand, StringComparer.Ordinal);
        return hash.ToHashCode();
    }
}
