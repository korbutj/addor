namespace Addor.Core.Auth;

/// <summary>
/// Maps Azure CLI error output into typed <see cref="AuthFailureKind"/> values.
/// </summary>
public static class AzureCliErrorClassifier
{
    private static readonly string[] NotFoundIndicators =
    [
        "'az' is not recognized",
        "not recognized as an internal or external command",
        "cannot find the file specified"
    ];

    // Checked before NotLoggedIn because AADSTS MFA/expired-session errors often include "Please run 'az login'".
    private static readonly string[] MfaOrSessionExpiredIndicators =
    [
        "AADSTS50076",
        "AADSTS50079",
        "AADSTS50158",
        "AADSTS50173",
        "AADSTS700082",
        "AADSTS70043",
        "AADSTS53003",
        "InteractionRequired",
        "multi-factor",
        "multifactor",
        "mfa",
        "refresh token has expired",
        "token has expired",
        "session has expired",
        "re-authenticate",
        "reauthenticate",
        "interactive authentication is needed"
    ];

    private static readonly string[] NotLoggedInIndicators =
    [
        "az login",
        "not logged in",
        "no subscription found",
        "please set a default subscription",
        "no active account"
    ];

    public static AuthFailureKind Classify(string? standardError, string? standardOutput = null)
    {
        var combined = string.Join(
            Environment.NewLine,
            new[] { standardError, standardOutput }.Where(static s => !string.IsNullOrWhiteSpace(s)));

        if (string.IsNullOrWhiteSpace(combined))
        {
            return AuthFailureKind.TransientError;
        }

        if (ContainsAny(combined, NotFoundIndicators))
        {
            return AuthFailureKind.AzCliNotFound;
        }

        if (ContainsAny(combined, MfaOrSessionExpiredIndicators))
        {
            return AuthFailureKind.MfaOrSessionExpired;
        }

        if (ContainsAny(combined, NotLoggedInIndicators))
        {
            return AuthFailureKind.NotLoggedIn;
        }

        return AuthFailureKind.TransientError;
    }

    private static bool ContainsAny(string text, IReadOnlyList<string> indicators)
    {
        foreach (var indicator in indicators)
        {
            if (text.Contains(indicator, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}
