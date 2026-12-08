namespace Addor.Core.Auth;

/// <summary>
/// Categorizes failures encountered while acquiring an Azure DevOps token from the Azure CLI.
/// </summary>
public enum AuthFailureKind
{
    AzCliNotFound,
    NotLoggedIn,
    MfaOrSessionExpired,
    TransientError
}

/// <summary>
/// Represents an immutable OAuth access token acquired for Azure DevOps.
/// </summary>
public sealed record AccessTokenResult(
    string AccessToken,
    DateTimeOffset ExpiresAtUtc,
    string TokenType = "Bearer",
    string? TenantId = null,
    string? Subscription = null)
{
    public override string ToString()
    {
        return $"AccessTokenResult {{ TokenType = {TokenType}, ExpiresAtUtc = {ExpiresAtUtc:O}, TenantId = {TenantId ?? "<null>"}, Subscription = {Subscription ?? "<null>"}, AccessToken = [REDACTED] }}";
    }
}

/// <summary>
/// Exception thrown when acquiring an Azure DevOps access token fails.
/// </summary>
public sealed class AzdoAuthException : Exception
{
    public AuthFailureKind FailureKind { get; }

    public int? ExitCode { get; }

    public string? RawError { get; }

    public AzdoAuthException(
        AuthFailureKind failureKind,
        string message,
        Exception? innerException = null,
        int? exitCode = null,
        string? rawError = null)
        : base(message, innerException)
    {
        FailureKind = failureKind;
        ExitCode = exitCode;
        RawError = rawError;
    }
}

/// <summary>
/// Represents the current Azure DevOps authentication state of the application.
/// </summary>
public enum AuthState
{
    Unknown,
    Authenticated,
    AuthRequired,
    Unavailable
}

/// <summary>
/// Immutable snapshot of the current authentication state.
/// </summary>
public sealed record AuthStateSnapshot(
    AuthState State,
    AuthFailureKind? FailureKind,
    string? Message,
    DateTimeOffset TimestampUtc);

/// <summary>
/// Event arguments raised when the authentication state transitions.
/// </summary>
public sealed class AuthStateChangedEventArgs : EventArgs
{
    public AuthState PreviousState { get; }

    public AuthState CurrentState { get; }

    public AuthFailureKind? FailureKind { get; }

    public string? Message { get; }

    public DateTimeOffset TimestampUtc { get; }

    public AuthStateChangedEventArgs(
        AuthState previousState,
        AuthState currentState,
        AuthFailureKind? failureKind,
        string? message,
        DateTimeOffset timestampUtc)
    {
        PreviousState = previousState;
        CurrentState = currentState;
        FailureKind = failureKind;
        Message = message;
        TimestampUtc = timestampUtc;
    }
}
