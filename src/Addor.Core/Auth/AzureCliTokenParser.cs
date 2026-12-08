using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Addor.Core.Auth;

/// <summary>
/// Parses the JSON output produced by <c>az account get-access-token --output json</c>.
/// </summary>
public static partial class AzureCliTokenParser
{
    public static AccessTokenResult Parse(string json, TimeZoneInfo? localTimeZone = null)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            throw new AzdoAuthException(
                AuthFailureKind.TransientError,
                "Azure CLI returned an empty token response.");
        }

        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                throw new AzdoAuthException(
                    AuthFailureKind.TransientError,
                    "Azure CLI token response was not a JSON object.");
            }

            var root = document.RootElement;
            var accessToken = TryGetNonEmptyString(root, "accessToken")
                ?? throw new AzdoAuthException(
                    AuthFailureKind.TransientError,
                    "Azure CLI token response did not contain a valid accessToken.");

            var expiresAtUtc = ParseExpiresAtUtc(root, localTimeZone ?? TimeZoneInfo.Local);
            var tokenType = TryGetNonEmptyString(root, "tokenType") ?? "Bearer";
            var tenantId = TryGetNonEmptyString(root, "tenant");
            var subscription = TryGetNonEmptyString(root, "subscription");

            return new AccessTokenResult(
                AccessToken: accessToken,
                ExpiresAtUtc: expiresAtUtc,
                TokenType: tokenType,
                TenantId: tenantId,
                Subscription: subscription);
        }
        catch (JsonException ex)
        {
            throw new AzdoAuthException(
                AuthFailureKind.TransientError,
                "Failed to parse JSON token output from Azure CLI.",
                innerException: ex);
        }
    }

    private static DateTimeOffset ParseExpiresAtUtc(JsonElement root, TimeZoneInfo localTimeZone)
    {
        if (root.TryGetProperty("expires_on", out var expiresOnUnix))
        {
            if (expiresOnUnix.ValueKind == JsonValueKind.Number && expiresOnUnix.TryGetInt64(out var unixNumber))
            {
                return DateTimeOffset.FromUnixTimeSeconds(unixNumber);
            }

            if (expiresOnUnix.ValueKind == JsonValueKind.String
                && long.TryParse(
                    expiresOnUnix.GetString(),
                    NumberStyles.Integer,
                    CultureInfo.InvariantCulture,
                    out var unixString))
            {
                return DateTimeOffset.FromUnixTimeSeconds(unixString);
            }
        }

        var expiresOnText = TryGetNonEmptyString(root, "expiresOn");
        if (expiresOnText is not null)
        {
            if (HasExplicitUtcOffset(expiresOnText)
                && DateTimeOffset.TryParse(
                    expiresOnText,
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.RoundtripKind,
                    out var dtoWithOffset))
            {
                return dtoWithOffset.ToUniversalTime();
            }

            if (DateTime.TryParse(
                    expiresOnText,
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.None,
                    out var naiveLocal))
            {
                var unspecified = DateTime.SpecifyKind(naiveLocal, DateTimeKind.Unspecified);
                var offset = localTimeZone.GetUtcOffset(unspecified);
                return new DateTimeOffset(unspecified, offset).ToUniversalTime();
            }
        }

        throw new AzdoAuthException(
            AuthFailureKind.TransientError,
            "Azure CLI token response did not contain a valid expires_on or expiresOn timestamp.");
    }

    private static string? TryGetNonEmptyString(JsonElement root, string propertyName)
    {
        if (!root.TryGetProperty(propertyName, out var property) || property.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        var value = property.GetString();
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }

    private static bool HasExplicitUtcOffset(string value)
    {
        return value.EndsWith("Z", StringComparison.OrdinalIgnoreCase)
            || ExplicitOffsetSuffixRegex().IsMatch(value);
    }

    [GeneratedRegex(@"[+-]\d{2}:?\d{2}$", RegexOptions.CultureInvariant)]
    private static partial Regex ExplicitOffsetSuffixRegex();
}
