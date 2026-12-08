namespace Addor.Core.Auth;

/// <summary>
/// Tracks and publishes transitions in Azure DevOps authentication state.
/// </summary>
public interface IAuthStateTracker
{
    AuthState CurrentState { get; }

    AuthStateSnapshot CurrentSnapshot { get; }

    event EventHandler<AuthStateChangedEventArgs>? AuthStateChanged;

    void TransitionTo(AuthState newState, AuthFailureKind? failureKind = null, string? message = null);
}

/// <summary>
/// Thread-safe default implementation of <see cref="IAuthStateTracker"/>.
/// </summary>
public sealed class AuthStateTracker : IAuthStateTracker
{
    private readonly TimeProvider _timeProvider;
    private readonly Lock _syncRoot = new();
    private AuthStateSnapshot _snapshot;

    public AuthStateTracker(TimeProvider? timeProvider = null)
    {
        _timeProvider = timeProvider ?? TimeProvider.System;
        _snapshot = new AuthStateSnapshot(AuthState.Unknown, null, null, _timeProvider.GetUtcNow());
    }

    public AuthState CurrentState
    {
        get
        {
            lock (_syncRoot)
            {
                return _snapshot.State;
            }
        }
    }

    public AuthStateSnapshot CurrentSnapshot
    {
        get
        {
            lock (_syncRoot)
            {
                return _snapshot;
            }
        }
    }

    public event EventHandler<AuthStateChangedEventArgs>? AuthStateChanged;

    public void TransitionTo(AuthState newState, AuthFailureKind? failureKind = null, string? message = null)
    {
        AuthStateChangedEventArgs? eventArgs = null;

        lock (_syncRoot)
        {
            var previous = _snapshot;
            if (newState == previous.State && failureKind == previous.FailureKind)
            {
                return;
            }

            var timestamp = _timeProvider.GetUtcNow();
            _snapshot = new AuthStateSnapshot(newState, failureKind, message, timestamp);
            eventArgs = new AuthStateChangedEventArgs(
                previous.State,
                newState,
                failureKind,
                message,
                timestamp);
        }

        AuthStateChanged?.Invoke(this, eventArgs);
    }
}
