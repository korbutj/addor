namespace Addor.Core.Configuration;

/// <summary>
/// Selects which AI backend is used for notification triage and Claude Code re-target suggestions.
/// </summary>
public enum TriageProvider
{
    /// <summary>
    /// Local OpenAI-compatible HTTP endpoint (such as Ollama, LM Studio, or llama.cpp).
    /// </summary>
    Local = 0,

    /// <summary>
    /// OpenAI Chat Completions API (for example, gpt-4o-mini or gpt-4.1-mini).
    /// </summary>
    OpenAi = 1,

    /// <summary>
    /// Anthropic Messages API (for example, claude-haiku-4-5).
    /// </summary>
    Anthropic = 2,

    /// <summary>
    /// Local Claude CLI process (for example, <c>claude -p --model haiku</c>).
    /// </summary>
    ClaudeCli = 3,

    /// <summary>
    /// Local Codex CLI process (for example, <c>codex exec -m gpt-4o-mini -</c>).
    /// </summary>
    CodexCli = 4,

    /// <summary>
    /// Custom local CLI process configured with command and argument template.
    /// </summary>
    CustomCli = 5
}

/// <summary>
/// Controls how a CLI triage provider returns its response to Addor.
/// </summary>
public enum TriageCliOutputMode
{
    /// <summary>
    /// Read the response directly from the CLI process standard output.
    /// </summary>
    Stdout = 0,

    /// <summary>
    /// Save the response to a <c>.md</c> file (via <c>{outputFile}</c> or captured stdout) and read it back.
    /// </summary>
    MarkdownFile = 1
}

/// <summary>
/// Helper classification methods for <see cref="TriageProvider"/>.
/// </summary>
public static class TriageProviderExtensions
{
    public static bool IsCliProvider(this TriageProvider provider) =>
        provider is TriageProvider.ClaudeCli or TriageProvider.CodexCli or TriageProvider.CustomCli;

    public static bool IsHttpProvider(this TriageProvider provider) =>
        provider is TriageProvider.Local or TriageProvider.OpenAi or TriageProvider.Anthropic;
}
