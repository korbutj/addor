namespace Addor.Core.Configuration;

/// <summary>
/// Supported CLI coding agents for notification re-targeting.
/// </summary>
public enum RetargetAgent
{
    Claude = 0,
    Codex = 1
}

/// <summary>
/// AI-suggested capability tier for a re-target session.
/// </summary>
public enum RetargetModelLevel
{
    Low = 0,
    Mid = 1,
    High = 2
}

/// <summary>
/// Maps re-target agents and model levels to their corresponding CLI model identifiers.
/// </summary>
public static class RetargetModelCatalog
{
    public const string ClaudeLowModel = "claude-haiku-5-5";
    public const string ClaudeMidModel = "claude-sonnet-5-5";
    public const string ClaudeHighModel = "claude-opus-5-5";

    public const string CodexLowModel = "gpt-6-luna";
    public const string CodexMidModel = "gpt-6.1-terra";
    public const string CodexHighModel = "gpt-6.2-sol";

    private static readonly IReadOnlyList<string> ClaudeModels =
        [ClaudeLowModel, ClaudeMidModel, ClaudeHighModel];

    private static readonly IReadOnlyList<string> CodexModels =
        [CodexLowModel, CodexMidModel, CodexHighModel];

    public static IReadOnlyList<string> GetSuggestedModels(RetargetAgent agent) => agent switch
    {
        RetargetAgent.Codex => CodexModels,
        _ => ClaudeModels
    };

    public static string GetModelForLevel(RetargetAgent agent, RetargetModelLevel level) => (agent, level) switch
    {
        (RetargetAgent.Claude, RetargetModelLevel.Low) => ClaudeLowModel,
        (RetargetAgent.Claude, RetargetModelLevel.Mid) => ClaudeMidModel,
        (RetargetAgent.Claude, RetargetModelLevel.High) => ClaudeHighModel,
        (RetargetAgent.Codex, RetargetModelLevel.Low) => CodexLowModel,
        (RetargetAgent.Codex, RetargetModelLevel.Mid) => CodexMidModel,
        (RetargetAgent.Codex, RetargetModelLevel.High) => CodexHighModel,
        _ => ClaudeMidModel
    };

    public static bool TryGetLevel(RetargetAgent agent, string? model, out RetargetModelLevel level)
    {
        var trimmed = model?.Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            level = default;
            return false;
        }

        if (agent == RetargetAgent.Claude)
        {
            if (string.Equals(trimmed, ClaudeLowModel, StringComparison.OrdinalIgnoreCase))
            {
                level = RetargetModelLevel.Low;
                return true;
            }
            if (string.Equals(trimmed, ClaudeMidModel, StringComparison.OrdinalIgnoreCase))
            {
                level = RetargetModelLevel.Mid;
                return true;
            }
            if (string.Equals(trimmed, ClaudeHighModel, StringComparison.OrdinalIgnoreCase))
            {
                level = RetargetModelLevel.High;
                return true;
            }
        }
        else if (agent == RetargetAgent.Codex)
        {
            if (string.Equals(trimmed, CodexLowModel, StringComparison.OrdinalIgnoreCase))
            {
                level = RetargetModelLevel.Low;
                return true;
            }
            if (string.Equals(trimmed, CodexMidModel, StringComparison.OrdinalIgnoreCase))
            {
                level = RetargetModelLevel.Mid;
                return true;
            }
            if (string.Equals(trimmed, CodexHighModel, StringComparison.OrdinalIgnoreCase))
            {
                level = RetargetModelLevel.High;
                return true;
            }
        }

        level = default;
        return false;
    }

    public static string GetDisplayName(RetargetAgent agent) => agent switch
    {
        RetargetAgent.Codex => "Codex",
        _ => "Claude Code"
    };

    public static string GetLaunchButtonText(RetargetAgent agent) => agent switch
    {
        RetargetAgent.Codex => "Launch Codex",
        _ => "Launch Claude Code"
    };

    public static string GetCliCommand(RetargetAgent agent, AppConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        return agent switch
        {
            RetargetAgent.Codex => string.IsNullOrWhiteSpace(config.CodexCliCommand)
                ? AppConfig.DefaultCodexCliCommand
                : config.CodexCliCommand.Trim(),
            _ => string.IsNullOrWhiteSpace(config.ClaudeCliCommand)
                ? AppConfig.DefaultClaudeCliCommand
                : config.ClaudeCliCommand.Trim()
        };
    }

    public static string GetLevelDisplayLabel(RetargetModelLevel level) => level switch
    {
        RetargetModelLevel.Low => "low (luna / haiku)",
        RetargetModelLevel.Mid => "mid (terra / sonnet)",
        RetargetModelLevel.High => "high (sol / opus)",
        _ => level.ToString().ToLowerInvariant()
    };
}
