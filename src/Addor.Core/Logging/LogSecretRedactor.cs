using System.Diagnostics.CodeAnalysis;
using System.Text.RegularExpressions;

namespace Addor.Core.Logging;

/// <summary>
/// Redacts bearer tokens, authorization headers, JWTs, OAuth/Azure CLI JSON secrets,
/// and token query/header parameters from log text before persistence.
/// </summary>
public static partial class LogSecretRedactor
{
    public const string RedactedPlaceholder = "[REDACTED]";

    [return: NotNullIfNotNull(nameof(value))]
    public static string? Redact(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return value;
        }

        var redacted = AuthorizationHeaderRegex().Replace(value, "${prefix}" + RedactedPlaceholder);
        redacted = ApiKeyHeaderRegex().Replace(redacted, "${prefix}" + RedactedPlaceholder);
        redacted = JsonAuthorizationHeaderRegex().Replace(redacted, "${prefix}" + RedactedPlaceholder + "${suffix}");
        redacted = EscapedJsonAuthorizationHeaderRegex().Replace(redacted, "${prefix}" + RedactedPlaceholder + "${suffix}");
        redacted = JsonSecretFieldRegex().Replace(redacted, "${prefix}" + RedactedPlaceholder + "${suffix}");
        redacted = EscapedJsonSecretFieldRegex().Replace(redacted, "${prefix}" + RedactedPlaceholder + "${suffix}");
        redacted = BearerTokenRegex().Replace(redacted, "${prefix}" + RedactedPlaceholder);
        redacted = QueryOrKeyValueTokenRegex().Replace(redacted, "${prefix}" + RedactedPlaceholder);
        redacted = ProviderApiKeyRegex().Replace(redacted, RedactedPlaceholder);
        redacted = JwtRegex().Replace(redacted, RedactedPlaceholder);

        return redacted;
    }

    [GeneratedRegex(
        @"(?<prefix>\bAuthorization[ \t]*:[ \t]*)(?:""[^""\r\n]*""|(?:[A-Za-z0-9!#$%&'*+.^_`|~-]+[ \t]+)?[^\s,;""'\]\)}>]+)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 1000)]
    private static partial Regex AuthorizationHeaderRegex();

    [GeneratedRegex(
        @"(?<prefix>""Authorization""\s*:\s*"")[^""\r\n]*(?<suffix>"")",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 1000)]
    private static partial Regex JsonAuthorizationHeaderRegex();

    [GeneratedRegex(
        @"(?<prefix>\\""Authorization\\""\s*:\s*\\"")[^""\\\r\n]*(?<suffix>\\"")",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 1000)]
    private static partial Regex EscapedJsonAuthorizationHeaderRegex();

    [GeneratedRegex(
        @"(?<prefix>\b(?:x-api-key|api-key)[ \t]*:[ \t]*)(?:""[^""\r\n]*""|[^\s,;""'\]\)}>]+)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 1000)]
    private static partial Regex ApiKeyHeaderRegex();

    [GeneratedRegex(
        @"(?<prefix>""(?:access_?token|refresh_?token|id_?token|client_secret|api_?key|triageApiKey|x-api-key)""\s*:\s*"")[^""\r\n]*(?<suffix>"")",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 1000)]
    private static partial Regex JsonSecretFieldRegex();

    [GeneratedRegex(
        @"(?<prefix>\\""(?:access_?token|refresh_?token|id_?token|client_secret|api_?key|triageApiKey|x-api-key)\\""\s*:\s*\\"")[^""\\\r\n]*(?<suffix>\\"")",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 1000)]
    private static partial Regex EscapedJsonSecretFieldRegex();

    [GeneratedRegex(
        @"(?<prefix>\bBearer[ \t]+)(?:""[^""\r\n]*""|[^\s,;""'\]\)}>]+)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 1000)]
    private static partial Regex BearerTokenRegex();

    [GeneratedRegex(
        @"(?<prefix>(?<![A-Za-z0-9_])(?:access_?token|refresh_?token|id_?token|client_secret|pat)[ \t]*=[ \t]*)[^\s&#;""'\]\)}>]+",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 1000)]
    private static partial Regex QueryOrKeyValueTokenRegex();

    [GeneratedRegex(
        @"(?<![A-Za-z0-9_-])sk-(?:ant-|proj-)?[A-Za-z0-9_-]{16,}(?![A-Za-z0-9_-])",
        RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 1000)]
    private static partial Regex ProviderApiKeyRegex();

    [GeneratedRegex(
        @"(?<![A-Za-z0-9_-])eyJ[A-Za-z0-9_-]+\.[A-Za-z0-9_-]+\.[A-Za-z0-9_-]+=*(?![A-Za-z0-9_-])",
        RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 1000)]
    private static partial Regex JwtRegex();
}
