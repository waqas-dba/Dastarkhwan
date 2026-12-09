namespace CoreKit.Subscription.Services;

/// <summary>
/// The lifecycle worker's last-sweep record (D-127, B-20): when the most
/// recent sweep ran, how many due records it processed, and whether it
/// completed or failed (the failure is recorded as the exception TYPE NAME
/// only — never a message, never payload data). This is the operator
/// surface's answer to "is the lifecycle keeping up?": counts and
/// timestamps only, held in memory as a singleton — a host restart simply
/// resets it to "no sweep yet", which is itself the honest answer for a
/// fresh process. Written by <see cref="SubscriptionLifecycleWorker"/>
/// after every pass; read by the platform operations health endpoint in
/// the Web host composition.
/// </summary>
public sealed class SubscriptionLifecycleStatus
{
    private readonly object _gate = new();
    private DateTime? _lastSweepAtUtc;
    private int? _lastProcessedCount;
    private bool? _lastSweepSucceeded;
    private string? _lastFailureKind;

    /// <summary>UTC instant the most recent sweep FINISHED (successfully or
    /// not); null when this process has not completed a sweep yet.</summary>
    public DateTime? LastSweepAtUtc { get { lock (_gate) return _lastSweepAtUtc; } }

    /// <summary>Due records processed by the most recent successful sweep;
    /// null when no sweep has succeeded yet in this process.</summary>
    public int? LastProcessedCount { get { lock (_gate) return _lastProcessedCount; } }

    /// <summary>True when the most recent sweep completed; false when it
    /// threw; null when no sweep has run yet in this process.</summary>
    public bool? LastSweepSucceeded { get { lock (_gate) return _lastSweepSucceeded; } }

    /// <summary>The exception type name of the most recent failed sweep
    /// (e.g. "TimeoutException") — a kind, never a message: sweep failures
    /// can carry connection details that do not belong on an operator
    /// surface. Null when the last sweep succeeded or none has run.</summary>
    public string? LastFailureKind { get { lock (_gate) return _lastFailureKind; } }

    public void RecordSuccess(DateTime atUtc, int processed)
    {
        lock (_gate)
        {
            _lastSweepAtUtc = atUtc;
            _lastProcessedCount = processed;
            _lastSweepSucceeded = true;
            _lastFailureKind = null;
        }
    }

    public void RecordFailure(DateTime atUtc, string failureKind)
    {
        lock (_gate)
        {
            _lastSweepAtUtc = atUtc;
            _lastSweepSucceeded = false;
            _lastFailureKind = failureKind;
        }
    }
}
