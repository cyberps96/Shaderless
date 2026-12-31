namespace Shaderless.Core.Pipelines;

/// <summary>
/// Thread-safe UI outbound message queue with live-progress coalescing and strict causal ordering.
/// Designed so background threads enqueue payloads lock-free of the native UI toolkit and schedule
/// at most one main-thread drain callback at a time (avoiding Photino.Native's cross-thread
/// Photino::Invoke stack-use-after-return race on Linux/GTK).
/// </summary>
public sealed class UiMessageQueue
{
    private readonly object _gate = new();
    private readonly Queue<string> _orderedQueue = new();
    private string? _pendingLiveProgress;
    private bool _isReady;
    private bool _isClosing;
    private bool _drainScheduled;

    /// <summary>
    /// Marks the native UI window as created and ready to receive messages.
    /// Returns true if buffered messages are waiting and the caller should schedule a UI-thread drain.
    /// </summary>
    public bool MarkReady()
    {
        lock (_gate)
        {
            if (_isClosing)
                return false;

            _isReady = true;
            if (!HasPendingUnsafe || _drainScheduled)
                return false;

            _drainScheduled = true;
            return true;
        }
    }

    /// <summary>
    /// Marks the native UI window as closing and discards any pending outbound messages so nothing
    /// touches a tearing-down WebView / GTK widget.
    /// </summary>
    public void MarkClosing()
    {
        lock (_gate)
        {
            _isClosing = true;
            _orderedQueue.Clear();
            _pendingLiveProgress = null;
            _drainScheduled = false;
        }
    }

    /// <summary>
    /// Enqueues an ordered state, control, or terminal progress message.
    /// Any pending live-progress snapshot that arrived earlier is flushed ahead of this message
    /// so causal ordering is preserved (a stale live-progress update can never overwrite a terminal state).
    /// Returns true if the caller must schedule a main-thread drain callback.
    /// </summary>
    public bool EnqueueOrdered(string json)
    {
        ArgumentNullException.ThrowIfNull(json);

        lock (_gate)
        {
            if (_isClosing)
                return false;

            if (_pendingLiveProgress != null)
            {
                _orderedQueue.Enqueue(_pendingLiveProgress);
                _pendingLiveProgress = null;
            }

            _orderedQueue.Enqueue(json);
            return TryAcquireDrainScheduleUnsafe();
        }
    }

    /// <summary>
    /// Enqueues a non-terminal live compilation progress update.
    /// If an earlier live progress update has not been drained by the UI thread yet, this newer snapshot
    /// replaces it in-place instead of piling up thousands of obsolete IPC calls.
    /// Returns true if the caller must schedule a main-thread drain callback.
    /// </summary>
    public bool EnqueueCoalescedProgress(string json)
    {
        ArgumentNullException.ThrowIfNull(json);

        lock (_gate)
        {
            if (_isClosing)
                return false;

            _pendingLiveProgress = json;
            return TryAcquireDrainScheduleUnsafe();
        }
    }

    /// <summary>
    /// Called on the UI main thread inside the drain loop to fetch the next outbound message.
    /// When the queue becomes empty, atomically clears the scheduled flag so future enqueues
    /// will schedule a fresh main-thread wakeup without race windows.
    /// </summary>
    public bool TryDequeue(out string? json)
    {
        lock (_gate)
        {
            if (_isClosing || !_isReady)
            {
                json = null;
                _drainScheduled = false;
                return false;
            }

            if (_orderedQueue.Count > 0)
            {
                json = _orderedQueue.Dequeue();
                return true;
            }

            if (_pendingLiveProgress != null)
            {
                json = _pendingLiveProgress;
                _pendingLiveProgress = null;
                return true;
            }

            json = null;
            _drainScheduled = false;
            return false;
        }
    }

    /// <summary>
    /// Resets the scheduled state if scheduling a native main-thread wakeup threw or was unavailable,
    /// allowing fallback or subsequent retries.
    /// </summary>
    public void NotifyWakeupFailed()
    {
        lock (_gate)
        {
            _drainScheduled = false;
        }
    }

    public bool IsClosing
    {
        get
        {
            lock (_gate)
            {
                return _isClosing;
            }
        }
    }

    private bool HasPendingUnsafe => _orderedQueue.Count > 0 || _pendingLiveProgress != null;

    private bool TryAcquireDrainScheduleUnsafe()
    {
        if (!_isReady || _drainScheduled)
            return false;

        _drainScheduled = true;
        return true;
    }
}
