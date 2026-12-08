namespace Addor.Core.Auth;

/// <summary>
/// Result of attempting to run an interactive <c>az login</c> process.
/// </summary>
public sealed record AzLoginLaunchResult(
    bool Succeeded,
    int? ExitCode = null,
    AuthFailureKind? FailureKind = null,
    string? ErrorMessage = null);

/// <summary>
/// Launches an interactive Azure CLI sign-in flow for user re-authentication.
/// </summary>
public interface IAzureCliLoginLauncher
{
    Task<AzLoginLaunchResult> LaunchInteractiveLoginAsync(CancellationToken cancellationToken = default);
}
