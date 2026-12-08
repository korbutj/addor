using Addor.Core.Configuration;
using Addor.Core.Tray;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Addor.Core.Auth;

/// <summary>
/// Connects authentication state transitions to tray warning indicators, rate-limited balloon alerts,
/// and single-flight interactive <c>az login</c> recovery.
/// </summary>
public sealed class AuthRecoveryCoordinator : IAuthRecoveryCoordinator, IHostedService
{
    public const string DefaultAzLoginLabel = "Sign in with Azure CLI (az login)";
    public const string SigningInAzLoginLabel = "Signing in with Azure CLI...";
    public static readonly TimeSpan DefaultAlertCooldown = TimeSpan.FromMinutes(15);

    private readonly IAuthStateTracker _authStateTracker;
    private readonly ITrayController _trayController;
    private readonly ICachingAzdoTokenProvider _tokenProvider;
    private readonly IUserIdentityService _userIdentityService;
    private readonly IConfigService _configService;
    private readonly IAzureCliLoginLauncher _loginLauncher;
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _alertCooldown;
    private readonly ILogger<AuthRecoveryCoordinator> _logger;
    private readonly Lock _stateLock = new();

    private bool _isWarningActive;
    private AuthFailureKind? _activeFailureKind;
    private DateTimeOffset? _lastAlertTimestampUtc;
    private AuthFailureKind? _lastAlertFailureKind;
    private int _loginInProgress;
    private int _disposed;

    public AuthRecoveryCoordinator(
        IAuthStateTracker authStateTracker,
        ITrayController trayController,
        ICachingAzdoTokenProvider tokenProvider,
        IUserIdentityService userIdentityService,
        IConfigService configService,
        IAzureCliLoginLauncher loginLauncher,
        TimeProvider? timeProvider = null,
        TimeSpan? alertCooldown = null,
        ILogger<AuthRecoveryCoordinator>? logger = null)
    {
        _authStateTracker = authStateTracker ?? throw new ArgumentNullException(nameof(authStateTracker));
        _trayController = trayController ?? throw new ArgumentNullException(nameof(trayController));
        _tokenProvider = tokenProvider ?? throw new ArgumentNullException(nameof(tokenProvider));
        _userIdentityService = userIdentityService ?? throw new ArgumentNullException(nameof(userIdentityService));
        _configService = configService ?? throw new ArgumentNullException(nameof(configService));
        _loginLauncher = loginLauncher ?? throw new ArgumentNullException(nameof(loginLauncher));
        _timeProvider = timeProvider ?? TimeProvider.System;
        _logger = logger ?? NullLogger<AuthRecoveryCoordinator>.Instance;

        var resolvedCooldown = alertCooldown ?? DefaultAlertCooldown;
        ArgumentOutOfRangeException.ThrowIfLessThan(resolvedCooldown, TimeSpan.Zero);
        _alertCooldown = resolvedCooldown;

        _authStateTracker.AuthStateChanged += OnAuthStateChanged;
        _trayController.RunAzLoginRequested += OnRunAzLoginRequested;
    }

    public bool IsWarningActive
    {
        get
        {
            lock (_stateLock)
            {
                return _isWarningActive;
            }
        }
    }

    public bool IsLoginInProgress => Volatile.Read(ref _loginInProgress) != 0;

    public AuthFailureKind? ActiveFailureKind
    {
        get
        {
            lock (_stateLock)
            {
                return _activeFailureKind;
            }
        }
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _disposed) == 0)
        {
            var snapshot = _authStateTracker.CurrentSnapshot;
            HandleAuthState(snapshot.State, snapshot.FailureKind, snapshot.Message);
        }

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public async Task<AuthRecoveryResult> TriggerAzLoginRecoveryAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        if (Interlocked.CompareExchange(ref _loginInProgress, 1, 0) != 0)
        {
            _logger.LogDebug("Ignoring concurrent Azure CLI sign-in request because login is already in progress.");
            return new AuthRecoveryResult(
                AuthRecoveryOutcome.AlreadyInProgress,
                Message: "Azure CLI sign-in is already in progress.");
        }

        try
        {
            cancellationToken.ThrowIfCancellationRequested();

            _trayController.SetAzLoginActionState(enabled: false, label: SigningInAzLoginLabel);

            var loginResult = await _loginLauncher.LaunchInteractiveLoginAsync(cancellationToken).ConfigureAwait(false);
            if (!loginResult.Succeeded)
            {
                var failureKind = loginResult.FailureKind ?? AuthFailureKind.NotLoggedIn;
                var targetState = MapFailureKindToAuthState(failureKind);
                var errorMessage = string.IsNullOrWhiteSpace(loginResult.ErrorMessage)
                    ? "Azure CLI sign-in failed."
                    : loginResult.ErrorMessage;

                _authStateTracker.TransitionTo(targetState, failureKind, errorMessage);
                EnsureWarningAndTrayExpired(failureKind);

                return new AuthRecoveryResult(
                    AuthRecoveryOutcome.LoginFailed,
                    FailureKind: failureKind,
                    Message: errorMessage);
            }

            _tokenProvider.Invalidate();
            _userIdentityService.Invalidate();

            try
            {
                await _tokenProvider.RefreshAccessTokenAsync(staleAccessToken: null, cancellationToken).ConfigureAwait(false);
            }
            catch (AzdoAuthException ex)
            {
                _logger.LogWarning(ex, "Token re-acquisition failed after interactive Azure CLI login.");
                var targetState = MapFailureKindToAuthState(ex.FailureKind);
                _authStateTracker.TransitionTo(targetState, ex.FailureKind, ex.Message);
                EnsureWarningAndTrayExpired(ex.FailureKind);

                return new AuthRecoveryResult(
                    AuthRecoveryOutcome.TokenAcquisitionFailed,
                    FailureKind: ex.FailureKind,
                    Message: ex.Message);
            }

            var orgUrl = _configService.Current.OrganizationUrl;
            AzdoUserIdentity? resolvedUser = null;
            if (!string.IsNullOrWhiteSpace(orgUrl))
            {
                try
                {
                    resolvedUser = await _userIdentityService.GetCurrentUserAsync(orgUrl, cancellationToken).ConfigureAwait(false);
                }
                catch (AzdoAuthException ex)
                {
                    _logger.LogWarning(ex, "Identity resolution via connectionData failed after interactive Azure CLI login.");
                    var targetState = MapFailureKindToAuthState(ex.FailureKind);
                    _authStateTracker.TransitionTo(targetState, ex.FailureKind, ex.Message);
                    EnsureWarningAndTrayExpired(ex.FailureKind);

                    return new AuthRecoveryResult(
                        AuthRecoveryOutcome.IdentityResolutionFailed,
                        FailureKind: ex.FailureKind,
                        Message: ex.Message);
                }
            }

            _authStateTracker.TransitionTo(AuthState.Authenticated);
            if (IsWarningActive || _trayController.CurrentStatus == TrayStatus.AuthExpired)
            {
                ClearWarningAndRestoreTray();
            }

            _logger.LogInformation("Azure CLI sign-in recovery succeeded; authentication restored.");
            return new AuthRecoveryResult(AuthRecoveryOutcome.Succeeded, ResolvedUser: resolvedUser);
        }
        catch (OperationCanceledException)
        {
            _logger.LogInformation("Azure CLI sign-in recovery was cancelled.");
            return new AuthRecoveryResult(
                AuthRecoveryOutcome.Cancelled,
                Message: "Azure CLI sign-in was cancelled.");
        }
        finally
        {
            Interlocked.Exchange(ref _loginInProgress, 0);
            _trayController.SetAzLoginActionState(enabled: true, label: DefaultAzLoginLabel);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _authStateTracker.AuthStateChanged -= OnAuthStateChanged;
        _trayController.RunAzLoginRequested -= OnRunAzLoginRequested;
    }

    private void OnAuthStateChanged(object? sender, AuthStateChangedEventArgs e)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        HandleAuthState(e.CurrentState, e.FailureKind, e.Message);
    }

    private void OnRunAzLoginRequested(object? sender, EventArgs e)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        _ = TriggerAzLoginRecoverySafeAsync();
    }

    private async Task TriggerAzLoginRecoverySafeAsync()
    {
        try
        {
            await TriggerAzLoginRecoveryAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unhandled exception during Azure CLI sign-in recovery.");
        }
    }

    private void HandleAuthState(AuthState state, AuthFailureKind? failureKind, string? message)
    {
        if (state is AuthState.AuthRequired or AuthState.Unavailable &&
            failureKind is AuthFailureKind.NotLoggedIn or AuthFailureKind.MfaOrSessionExpired or AuthFailureKind.AzCliNotFound)
        {
            var resolvedFailureKind = failureKind.Value;
            bool shouldAlert;

            lock (_stateLock)
            {
                _isWarningActive = true;
                _activeFailureKind = resolvedFailureKind;

                var now = _timeProvider.GetUtcNow();
                shouldAlert = !_lastAlertTimestampUtc.HasValue
                    || _lastAlertFailureKind != resolvedFailureKind
                    || (now - _lastAlertTimestampUtc.Value) >= _alertCooldown;

                if (shouldAlert)
                {
                    _lastAlertTimestampUtc = now;
                    _lastAlertFailureKind = resolvedFailureKind;
                }
            }

            _trayController.SetStatus(TrayStatus.AuthExpired, GetStatusDetail(resolvedFailureKind));
            _trayController.SetAzLoginActionState(enabled: !IsLoginInProgress, label: DefaultAzLoginLabel);

            if (shouldAlert)
            {
                var (title, alertMessage) = GetWarningAlertContent(resolvedFailureKind, message);
                TrayAction? clickAction = resolvedFailureKind == AuthFailureKind.AzCliNotFound
                    ? null
                    : TrayAction.RunAzLogin;
                _trayController.ShowWarningAlert(title, alertMessage, clickAction);
            }

            return;
        }

        if (state == AuthState.Authenticated)
        {
            ClearWarningAndRestoreTray();
        }
    }

    private void ClearWarningAndRestoreTray()
    {
        lock (_stateLock)
        {
            _isWarningActive = false;
            _activeFailureKind = null;
            _lastAlertTimestampUtc = null;
            _lastAlertFailureKind = null;
        }

        if (_trayController.CurrentStatus == TrayStatus.AuthExpired)
        {
            _trayController.SetStatus(TrayStatus.Healthy);
        }
    }

    private void EnsureWarningAndTrayExpired(AuthFailureKind failureKind)
    {
        AuthFailureKind detailKind;
        lock (_stateLock)
        {
            _isWarningActive = true;
            if (failureKind != AuthFailureKind.TransientError)
            {
                _activeFailureKind = failureKind;
            }
            else
            {
                _activeFailureKind ??= failureKind;
            }

            detailKind = _activeFailureKind ?? failureKind;
        }

        if (_trayController.CurrentStatus != TrayStatus.AuthExpired)
        {
            _trayController.SetStatus(TrayStatus.AuthExpired, GetStatusDetail(detailKind));
        }
    }

    private static AuthState MapFailureKindToAuthState(AuthFailureKind failureKind)
    {
        return failureKind switch
        {
            AuthFailureKind.NotLoggedIn => AuthState.AuthRequired,
            AuthFailureKind.MfaOrSessionExpired => AuthState.AuthRequired,
            AuthFailureKind.AzCliNotFound => AuthState.Unavailable,
            AuthFailureKind.TransientError => AuthState.Unavailable,
            _ => AuthState.Unavailable
        };
    }

    private static string GetStatusDetail(AuthFailureKind failureKind)
    {
        return failureKind switch
        {
            AuthFailureKind.AzCliNotFound => "Azure CLI not found",
            AuthFailureKind.NotLoggedIn => "Azure CLI sign-in required",
            AuthFailureKind.MfaOrSessionExpired => "Azure DevOps session expired (run az login)",
            _ => "Azure CLI sign-in required"
        };
    }

    private static (string Title, string Message) GetWarningAlertContent(AuthFailureKind failureKind, string? rawMessage)
    {
        return failureKind switch
        {
            AuthFailureKind.AzCliNotFound => (
                "Addor - Azure CLI not found",
                "Azure CLI ('az') was not found. Install Azure CLI and sign in with 'az login'."),
            AuthFailureKind.NotLoggedIn => (
                "Addor - Azure CLI sign-in required",
                "You are not signed in to Azure CLI. Click here or select 'Sign in with Azure CLI (az login)' to sign in."),
            AuthFailureKind.MfaOrSessionExpired => (
                "Addor - Sign-in expired",
                "Your Azure DevOps session or MFA token expired. Click here to run 'az login' and reconnect."),
            _ => (
                "Addor - Sign-in required",
                string.IsNullOrWhiteSpace(rawMessage) ? "Please sign in with Azure CLI ('az login')." : rawMessage)
        };
    }
}
