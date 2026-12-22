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
    public const string DefaultOpenAiTriageEndpointUrl = "https://api.openai.com/v1";
    public const string DefaultOpenAiTriageModelName = "gpt-4o-mini";
    public const string DefaultAnthropicTriageEndpointUrl = "https://api.anthropic.com/v1";
    public const string DefaultAnthropicTriageModelName = "claude-haiku-4-5";
    public const string DefaultClaudeCliTriageCommand = "claude";
    public const string DefaultClaudeCliTriageModelName = "claude-haiku-5-5";
    public const string DefaultClaudeCliTriageArguments = "-p --model {model}";
    public const string DefaultCodexCliTriageCommand = "codex";
    public const string DefaultCodexCliTriageModelName = "gpt-6-luna";
    public const string DefaultCodexCliTriageArgumentsStdout = "exec -m {model} -";
    public const string DefaultCodexCliTriageArgumentsMarkdown = "exec -m {model} -o {outputFile} -";
    public const int MinTriageTimeoutSeconds = 2;
    public const int MaxTriageTimeoutSeconds = 60;
    public const int DefaultTriageTimeoutSeconds = 8;
    public const string DefaultClaudeCliCommand = "claude";
    public const string DefaultCodexCliCommand = "codex";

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

    public TriageProvider TriageProvider { get; init; } = TriageProvider.Local;

    public string TriageEndpointUrl { get; init; } = DefaultTriageEndpointUrl;

    public string TriageModelName { get; init; } = DefaultTriageModelName;

    public string? TriageApiKey { get; init; }

    public string TriageCliCommand { get; init; } = string.Empty;

    public string TriageCliArguments { get; init; } = string.Empty;

    public TriageCliOutputMode TriageCliOutputMode { get; init; } = TriageCliOutputMode.Stdout;

    public string? TriageCliOutputDirectory { get; init; }

    public string? TriageCliWorkingDirectory { get; init; }

    public int TriageTimeoutSeconds { get; init; } = DefaultTriageTimeoutSeconds;

    public NotificationTriageCategory TriageFallbackCategory { get; init; } = NotificationTriageCategory.H00man;

    public IReadOnlyList<RepositoryMapping> RepositoryMappings { get; init; } = [];

    public ClaudeTerminalPreference ClaudeTerminalPreference { get; init; } = ClaudeTerminalPreference.Auto;

    public RetargetAgent DefaultRetargetAgent { get; init; } = RetargetAgent.Claude;

    public string ClaudeCliCommand { get; init; } = DefaultClaudeCliCommand;

    public string CodexCliCommand { get; init; } = DefaultCodexCliCommand;

    public AutoRetargetSettings AutoRetarget { get; init; } = new();

    /// <summary>
    /// Creates a new <see cref="AppConfig"/> instance populated with default values.
    /// </summary>
    public static AppConfig CreateDefault() => new();

    public static string GetDefaultTriageEndpointUrl(TriageProvider provider) => provider switch
    {
        TriageProvider.OpenAi => DefaultOpenAiTriageEndpointUrl,
        TriageProvider.Anthropic => DefaultAnthropicTriageEndpointUrl,
        _ => DefaultTriageEndpointUrl
    };

    public static string GetDefaultTriageModelName(TriageProvider provider) => provider switch
    {
        TriageProvider.OpenAi => DefaultOpenAiTriageModelName,
        TriageProvider.Anthropic => DefaultAnthropicTriageModelName,
        TriageProvider.ClaudeCli => DefaultClaudeCliTriageModelName,
        TriageProvider.CodexCli => DefaultCodexCliTriageModelName,
        TriageProvider.CustomCli => string.Empty,
        _ => DefaultTriageModelName
    };

    public static IReadOnlyList<string> GetSuggestedTriageModels(TriageProvider provider) => provider switch
    {
        TriageProvider.Local => [DefaultTriageModelName, "qwen3:8b", "llama3.2"],
        TriageProvider.OpenAi => [DefaultOpenAiTriageModelName, "gpt-4.1-mini", "gpt-4.1-nano", "gpt-4o", "o4-mini"],
        TriageProvider.Anthropic => [DefaultAnthropicTriageModelName, "claude-sonnet-4-5", "claude-opus-4-5", "claude-3-5-haiku-latest"],
        TriageProvider.ClaudeCli => ["claude-opus-5-5", "claude-sonnet-5-5", "claude-haiku-5-5"],
        TriageProvider.CodexCli => ["gpt-6-luna", "gpt-6.2-sol", "gpt-6.1-terra"],
        _ => []
    };

    public static string GetDefaultTriageCliCommand(TriageProvider provider) => provider switch
    {
        TriageProvider.ClaudeCli => DefaultClaudeCliTriageCommand,
        TriageProvider.CodexCli => DefaultCodexCliTriageCommand,
        _ => string.Empty
    };

    public static string GetDefaultTriageCliArguments(TriageProvider provider, TriageCliOutputMode outputMode) => (provider, outputMode) switch
    {
        (TriageProvider.ClaudeCli, _) => DefaultClaudeCliTriageArguments,
        (TriageProvider.CodexCli, TriageCliOutputMode.MarkdownFile) => DefaultCodexCliTriageArgumentsMarkdown,
        (TriageProvider.CodexCli, _) => DefaultCodexCliTriageArgumentsStdout,
        (TriageProvider.CustomCli, TriageCliOutputMode.MarkdownFile) => "{outputFile}",
        _ => string.Empty
    };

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
            && TriageProvider == other.TriageProvider
            && string.Equals(TriageEndpointUrl, other.TriageEndpointUrl, StringComparison.Ordinal)
            && string.Equals(TriageModelName, other.TriageModelName, StringComparison.Ordinal)
            && string.Equals(TriageApiKey, other.TriageApiKey, StringComparison.Ordinal)
            && string.Equals(TriageCliCommand, other.TriageCliCommand, StringComparison.Ordinal)
            && string.Equals(TriageCliArguments, other.TriageCliArguments, StringComparison.Ordinal)
            && TriageCliOutputMode == other.TriageCliOutputMode
            && string.Equals(TriageCliOutputDirectory, other.TriageCliOutputDirectory, StringComparison.Ordinal)
            && string.Equals(TriageCliWorkingDirectory, other.TriageCliWorkingDirectory, StringComparison.Ordinal)
            && TriageTimeoutSeconds == other.TriageTimeoutSeconds
            && TriageFallbackCategory == other.TriageFallbackCategory
            && RepositoryMappings.SequenceEqual(other.RepositoryMappings)
            && ClaudeTerminalPreference == other.ClaudeTerminalPreference
            && DefaultRetargetAgent == other.DefaultRetargetAgent
            && string.Equals(ClaudeCliCommand, other.ClaudeCliCommand, StringComparison.Ordinal)
            && string.Equals(CodexCliCommand, other.CodexCliCommand, StringComparison.Ordinal)
            && Equals(AutoRetarget, other.AutoRetarget);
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
        hash.Add(TriageProvider);
        hash.Add(TriageEndpointUrl, StringComparer.Ordinal);
        hash.Add(TriageModelName, StringComparer.Ordinal);
        hash.Add(TriageApiKey, StringComparer.Ordinal);
        hash.Add(TriageCliCommand, StringComparer.Ordinal);
        hash.Add(TriageCliArguments, StringComparer.Ordinal);
        hash.Add(TriageCliOutputMode);
        hash.Add(TriageCliOutputDirectory, StringComparer.Ordinal);
        hash.Add(TriageCliWorkingDirectory, StringComparer.Ordinal);
        hash.Add(TriageTimeoutSeconds);
        hash.Add(TriageFallbackCategory);
        hash.Add(RepositoryMappings.Count);
        foreach (var mapping in RepositoryMappings)
        {
            hash.Add(mapping);
        }
        hash.Add(ClaudeTerminalPreference);
        hash.Add(DefaultRetargetAgent);
        hash.Add(ClaudeCliCommand, StringComparer.Ordinal);
        hash.Add(CodexCliCommand, StringComparer.Ordinal);
        hash.Add(AutoRetarget);
        return hash.ToHashCode();
    }
}
