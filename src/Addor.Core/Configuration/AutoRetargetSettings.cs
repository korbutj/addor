using Addor.Core.Notifications;

namespace Addor.Core.Configuration;

/// <summary>
/// Controls how the Claude model is chosen when automatically re-targeting a PR comment.
/// </summary>
public enum AutoRetargetModelSelectionMode
{
    /// <summary>
    /// Prefer the AI-suggested capability tier when available and fall back to <see cref="AutoRetargetSettings.DefaultModel"/>.
    /// </summary>
    AiSuggestedWithDefaultFallback = 0,

    /// <summary>
    /// Always use <see cref="AutoRetargetSettings.DefaultModel"/> regardless of AI suggestions.
    /// </summary>
    AlwaysUseDefaultModel = 1
}

/// <summary>
/// Controls the Claude Code CLI <c>--permission-mode</c> flag used for auto-retargeted sessions.
/// </summary>
public enum AutoRetargetPermissionMode
{
    /// <summary>
    /// Standard interactive Claude Code prompts (no <c>--permission-mode</c> flag).
    /// </summary>
    Interactive = 0,

    /// <summary>
    /// Auto-accept file edits while prompting for shell commands (<c>--permission-mode acceptEdits</c>).
    /// </summary>
    AcceptEdits = 1,

    /// <summary>
    /// Claude Code native auto-accept mode (<c>--permission-mode auto</c>).
    /// </summary>
    Auto = 2,

    /// <summary>
    /// Skip all Claude Code permission prompts (<c>--permission-mode bypassPermissions</c>).
    /// </summary>
    BypassPermissions = 3
}

/// <summary>
/// Configuration governing automatic re-targeting of triaged PR comments to Claude Code sessions.
/// </summary>
public sealed record AutoRetargetSettings
{
    public const string DefaultClaudeModel = RetargetModelCatalog.ClaudeMidModel;

    public static readonly IReadOnlyList<NotificationPriority> DefaultEligiblePriorities =
        [NotificationPriority.P2, NotificationPriority.P3];

    public static readonly IReadOnlyList<NotificationPriority> OrderedSupportedPriorities =
        [NotificationPriority.P0, NotificationPriority.P1, NotificationPriority.P2, NotificationPriority.P3];

    public bool Enabled { get; init; } = false;

    public IReadOnlyList<NotificationPriority> EligiblePriorities { get; init; } = DefaultEligiblePriorities;

    public bool RequireAiTriageCategory { get; init; } = false;

    public bool IncludeOwnedPrComments { get; init; } = true;

    public bool IncludePrMentions { get; init; } = true;

    public string DefaultModel { get; init; } = DefaultClaudeModel;

    public AutoRetargetModelSelectionMode ModelSelectionMode { get; init; } =
        AutoRetargetModelSelectionMode.AiSuggestedWithDefaultFallback;

    public bool AutoCommit { get; init; } = false;

    public bool AutoPush { get; init; } = false;

    public bool AutoRespondToPrComment { get; init; } = false;

    public AutoRetargetPermissionMode PermissionMode { get; init; } = AutoRetargetPermissionMode.Interactive;

    /// <summary>
    /// Returns the Claude CLI <c>--permission-mode</c> argument value, or <see langword="null"/> for default interactive mode.
    /// </summary>
    public static string? GetClaudePermissionModeCliValue(AutoRetargetPermissionMode mode) => mode switch
    {
        AutoRetargetPermissionMode.AcceptEdits => "acceptEdits",
        AutoRetargetPermissionMode.Auto => "auto",
        AutoRetargetPermissionMode.BypassPermissions => "bypassPermissions",
        _ => null
    };

    public bool Equals(AutoRetargetSettings? other)
    {
        if (ReferenceEquals(this, other))
        {
            return true;
        }

        if (other is null)
        {
            return false;
        }

        return Enabled == other.Enabled
            && (EligiblePriorities ?? []).SequenceEqual(other.EligiblePriorities ?? [])
            && RequireAiTriageCategory == other.RequireAiTriageCategory
            && IncludeOwnedPrComments == other.IncludeOwnedPrComments
            && IncludePrMentions == other.IncludePrMentions
            && string.Equals(DefaultModel, other.DefaultModel, StringComparison.Ordinal)
            && ModelSelectionMode == other.ModelSelectionMode
            && AutoCommit == other.AutoCommit
            && AutoPush == other.AutoPush
            && AutoRespondToPrComment == other.AutoRespondToPrComment
            && PermissionMode == other.PermissionMode;
    }

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Enabled);
        var priorities = EligiblePriorities ?? [];
        hash.Add(priorities.Count);
        foreach (var priority in priorities)
        {
            hash.Add(priority);
        }

        hash.Add(RequireAiTriageCategory);
        hash.Add(IncludeOwnedPrComments);
        hash.Add(IncludePrMentions);
        hash.Add(DefaultModel, StringComparer.Ordinal);
        hash.Add(ModelSelectionMode);
        hash.Add(AutoCommit);
        hash.Add(AutoPush);
        hash.Add(AutoRespondToPrComment);
        hash.Add(PermissionMode);
        return hash.ToHashCode();
    }
}
