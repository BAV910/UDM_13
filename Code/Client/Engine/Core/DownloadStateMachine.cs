using UDM13.Client.Engine.Contracts;

namespace UDM13.Client.Engine.Core;

/// <summary>
/// Máy trạng thái an toàn đa luồng kiểm soát toàn bộ chuyển trạng thái hợp lệ của DownloadManager.
/// </summary>
public sealed class DownloadStateMachine
{
    private readonly Lock _sync = new();
    private DownloadState _currentState;

    public DownloadStateMachine(DownloadState initialState = DownloadState.Idle)
    {
        _currentState = initialState;
    }

    public DownloadState CurrentState
    {
        get
        {
            lock (_sync)
            {
                return _currentState;
            }
        }
    }

    public bool CanStart
    {
        get
        {
            lock (_sync)
            {
                return _currentState is DownloadState.Idle or DownloadState.Done or DownloadState.Failed;
            }
        }
    }

    public bool CanPause
    {
        get
        {
            lock (_sync)
            {
                return _currentState is DownloadState.Connecting or DownloadState.Downloading or DownloadState.Reconnecting;
            }
        }
    }

    public bool CanResume
    {
        get
        {
            lock (_sync)
            {
                return _currentState is DownloadState.Paused or DownloadState.Idle or DownloadState.Done or DownloadState.Failed;
            }
        }
    }

    public bool CanStop
    {
        get
        {
            lock (_sync)
            {
                return _currentState is DownloadState.Connecting or DownloadState.Downloading or DownloadState.Reconnecting or DownloadState.Paused;
            }
        }
    }

    public bool CanTransitionTo(DownloadState target)
    {
        lock (_sync)
        {
            return IsTransitionAllowed(_currentState, target);
        }
    }

    public DownloadStateChangedEventArgs TransitionTo(DownloadState target, string? message = null)
    {
        lock (_sync)
        {
            if (!IsTransitionAllowed(_currentState, target))
            {
                throw new InvalidOperationException(
                    $"Chuyển trạng thái không hợp lệ: từ '{_currentState}' sang '{target}'.");
            }

            DownloadState oldState = _currentState;
            _currentState = target;
            return new DownloadStateChangedEventArgs(oldState, target, message);
        }
    }

    public bool TryTransitionTo(
        DownloadState target,
        out DownloadStateChangedEventArgs? changedArgs,
        string? message = null)
    {
        lock (_sync)
        {
            if (_currentState == target || !IsTransitionAllowed(_currentState, target))
            {
                changedArgs = null;
                return false;
            }

            DownloadState oldState = _currentState;
            _currentState = target;
            changedArgs = new DownloadStateChangedEventArgs(oldState, target, message);
            return true;
        }
    }

    public static bool IsTransitionAllowed(DownloadState from, DownloadState to) => from switch
    {
        DownloadState.Idle => to is DownloadState.Connecting,
        DownloadState.Connecting => to is DownloadState.Downloading or DownloadState.Paused or DownloadState.Idle or DownloadState.Failed,
        DownloadState.Downloading => to is DownloadState.Paused or DownloadState.Reconnecting or DownloadState.Verifying or DownloadState.Idle or DownloadState.Failed,
        DownloadState.Reconnecting => to is DownloadState.Downloading or DownloadState.Paused or DownloadState.Idle or DownloadState.Failed,
        DownloadState.Paused => to is DownloadState.Connecting or DownloadState.Idle or DownloadState.Failed,
        DownloadState.Verifying => to is DownloadState.Done or DownloadState.Idle or DownloadState.Failed,
        DownloadState.Done => to is DownloadState.Idle or DownloadState.Connecting,
        DownloadState.Failed => to is DownloadState.Idle or DownloadState.Connecting,
        _ => false
    };
}
