using System.Text.Json;

namespace Addor.Core.Auth;

/// <summary>
/// Parses Azure DevOps <c>_apis/connectionData</c> JSON payloads into <see cref="AzdoUserIdentity"/> instances.
/// </summary>
public static class ConnectionDataParser
{
    public static AzdoUserIdentity Parse(string json, string organizationUrl, DateTimeOffset resolvedAtUtc)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            throw new AzdoAuthException(
                AuthFailureKind.TransientError,
                "Azure DevOps connectionData response was empty.");
        }

        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !TryGetPropertyIgnoreCase(document.RootElement, "authenticatedUser", out var authenticatedUser) ||
                authenticatedUser.ValueKind != JsonValueKind.Object)
            {
                throw new AzdoAuthException(
                    AuthFailureKind.TransientError,
                    "Azure DevOps connectionData response did not contain an authenticatedUser object.");
            }

            if (!TryGetStringIgnoreCase(authenticatedUser, "id", out var idString) ||
                !Guid.TryParse(idString, out var userId) ||
                userId == Guid.Empty)
            {
                throw new AzdoAuthException(
                    AuthFailureKind.TransientError,
                    "Azure DevOps connectionData response did not contain a valid authenticatedUser.id GUID.");
            }

            var displayName = TryGetNonEmptyStringIgnoreCase(authenticatedUser, "providerDisplayName")
                ?? TryGetNonEmptyStringIgnoreCase(authenticatedUser, "customDisplayName");

            if (displayName is null)
            {
                throw new AzdoAuthException(
                    AuthFailureKind.TransientError,
                    "Azure DevOps connectionData response did not contain a providerDisplayName.");
            }

            var uniqueName = ExtractUniqueName(authenticatedUser);
            var descriptor = TryGetNonEmptyStringIgnoreCase(authenticatedUser, "subjectDescriptor")
                ?? TryGetNonEmptyStringIgnoreCase(authenticatedUser, "descriptor");

            return new AzdoUserIdentity(
                Id: userId,
                ProviderDisplayName: displayName,
                UniqueName: uniqueName,
                OrganizationUrl: organizationUrl,
                ResolvedAtUtc: resolvedAtUtc,
                Descriptor: descriptor);
        }
        catch (JsonException ex)
        {
            throw new AzdoAuthException(
                AuthFailureKind.TransientError,
                "Failed to parse Azure DevOps connectionData response.",
                ex);
        }
    }

    private static string? ExtractUniqueName(JsonElement authenticatedUser)
    {
        if (TryGetPropertyIgnoreCase(authenticatedUser, "properties", out var properties) &&
            properties.ValueKind == JsonValueKind.Object)
        {
            var account = ExtractPropertyValue(properties, "Account");
            if (account is not null)
            {
                return account;
            }
        }

        var uniqueName = TryGetNonEmptyStringIgnoreCase(authenticatedUser, "uniqueName");
        if (uniqueName is not null)
        {
            return uniqueName;
        }

        if (TryGetPropertyIgnoreCase(authenticatedUser, "properties", out properties) &&
            properties.ValueKind == JsonValueKind.Object)
        {
            var mail = ExtractPropertyValue(properties, "Mail");
            if (mail is not null)
            {
                return mail;
            }
        }

        return null;
    }

    private static string? ExtractPropertyValue(JsonElement properties, string propertyName)
    {
        if (!TryGetPropertyIgnoreCase(properties, propertyName, out var prop))
        {
            return null;
        }

        if (prop.ValueKind == JsonValueKind.String)
        {
            var str = prop.GetString();
            return string.IsNullOrWhiteSpace(str) ? null : str.Trim();
        }

        if (prop.ValueKind == JsonValueKind.Object)
        {
            return TryGetNonEmptyStringIgnoreCase(prop, "$value");
        }

        return null;
    }

    private static bool TryGetPropertyIgnoreCase(JsonElement element, string propertyName, out JsonElement value)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            if (element.TryGetProperty(propertyName, out value))
            {
                return true;
            }

            foreach (var property in element.EnumerateObject())
            {
                if (string.Equals(property.Name, propertyName, StringComparison.OrdinalIgnoreCase))
                {
                    value = property.Value;
                    return true;
                }
            }
        }

        value = default;
        return false;
    }

    private static bool TryGetStringIgnoreCase(JsonElement element, string propertyName, out string? value)
    {
        if (TryGetPropertyIgnoreCase(element, propertyName, out var prop) &&
            prop.ValueKind == JsonValueKind.String)
        {
            value = prop.GetString();
            return true;
        }

        value = null;
        return false;
    }

    private static string? TryGetNonEmptyStringIgnoreCase(JsonElement element, string propertyName)
    {
        if (TryGetStringIgnoreCase(element, propertyName, out var value) &&
            !string.IsNullOrWhiteSpace(value))
        {
            return value.Trim();
        }

        return null;
    }
}
