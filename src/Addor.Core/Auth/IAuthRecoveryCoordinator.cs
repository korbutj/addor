namespace Addor.Core.Auth;

/// <summary>
/// Outcome of an interactive Azure CLI sign-in recovery attempt.
/// </summary>
public enum AuthRecoveryOutcome
{
    Succeeded,
    AlreadyInProgress,
    LoginFailed,
    TokenAcquisitionFailed,
    IdentityResolutionFailed,
    Cancelled
}

/// <summary>
/// Result returned by <see cref="IAuthRecoveryCoordinator.TriggerAzLoginRecoveryAsync"/>.
/// </summary>
public sealed record AuthRecoveryResult(
    AuthRecoveryOutcome Outcome,
    AuthFailureKind? FailureKind = null,
    string? Message = null,
    AzdoUserIdentity? ResolvedUser = null);

/// <summary>
/// Coordinates auth-expired tray warnings, rate-limited user alerts, and one-click <c>az login</c> recovery.
/// </summary>
public interface IAuthRecoveryCoordinator : IDisposable
{
    bool IsWarningActive { get; }

    bool IsLoginInProgress { get; }

    AuthFailureKind? ActiveFailureKind { get; }

    Task<AuthRecoveryResult> TriggerAzLoginRecoveryAsync(CancellationToken cancellationToken = default);
}
