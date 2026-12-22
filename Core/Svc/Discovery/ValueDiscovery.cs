namespace R3Config.Svc.Discovery;

public enum DiscoveryObservation
{
    ControlledChange,
    UnchangedControl,
    Other
}

public enum ValueDiscoveryConfidence
{
    Candidate,
    Correlated,
    MultipleCorrelatedAddresses,
    Located
}

public sealed record ValueDiscoveryAssessment(
    ValueDiscoveryConfidence Confidence,
    int RemainingCandidates,
    int ControlledChanges,
    int UnchangedControls,
    long UnreadCandidates);

// A trace belongs to one boot. Caller observations describe deliberate
// interventions or controls. Correlation alone cannot identify which address
// owns game state when mirrors follow the same observations.
public sealed class ValueDiscovery
{
    private ValueDiscovery(
        string session, int sequence, MemoryScanResult result, int changes, int controls, long unread)
    {
        Session = session;
        Sequence = sequence;
        Result = result;
        _changes = changes;
        _controls = controls;
        _unread = unread;
    }

    private readonly int _changes;
    private readonly int _controls;
    private readonly long _unread;

    public string Session { get; }
    public int Sequence { get; }
    public MemoryScanResult Result { get; }

    public ValueDiscoveryAssessment Assessment => new(
        Result.Count == 0 || _changes == 0
            ? ValueDiscoveryConfidence.Candidate
            : Result.Count > 1
                ? ValueDiscoveryConfidence.MultipleCorrelatedAddresses
                : _changes >= 2 && _controls > 0 && _unread == 0
                    ? ValueDiscoveryConfidence.Located
                    : ValueDiscoveryConfidence.Correlated,
        Result.Count, _changes, _controls, _unread);

    public static ValueDiscovery Begin(string session, MemoryScanResult initial, int snapshotSequence = 0)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(session);
        ArgumentNullException.ThrowIfNull(initial);
        ArgumentOutOfRangeException.ThrowIfNegative(snapshotSequence);
        return new ValueDiscovery(session, snapshotSequence, initial, 0, 0, initial.Unread);
    }

    public ValueDiscovery Refine(
        string session,
        int snapshotSequence,
        GuestMemoryRead read,
        MemoryScanFilter filter,
        DiscoveryObservation observation,
        CancellationToken cancellationToken = default)
    {
        Check(session, snapshotSequence, filter, observation);
        return Refine(session, snapshotSequence, MemoryScanner.Next(read, Result, filter, cancellationToken), filter, observation);
    }

    // The same step with a refinement that was already made, for a sweep whose
    // values arrived over several snapshots. The sequence is its last one.
    public ValueDiscovery Refine(
        string session,
        int snapshotSequence,
        MemoryScanResult next,
        MemoryScanFilter filter,
        DiscoveryObservation observation)
    {
        Check(session, snapshotSequence, filter, observation);
        ArgumentNullException.ThrowIfNull(next);
        if (!ReferenceEquals(next.PreviousKey, Result.Key))
        {
            throw new ArgumentException("The result was not refined from this trace.", nameof(next));
        }

        return new ValueDiscovery(
            Session, snapshotSequence, next,
            _changes + (observation == DiscoveryObservation.ControlledChange ? 1 : 0),
            _controls + (observation == DiscoveryObservation.UnchangedControl ? 1 : 0),
            _unread + next.Unread);
    }

    private void Check(string session, int snapshotSequence, MemoryScanFilter filter, DiscoveryObservation observation)
    {
        if (!string.Equals(Session, session, StringComparison.Ordinal) || snapshotSequence <= Sequence)
        {
            throw new ArgumentException("Refinement requires a newer snapshot of the same boot.", nameof(snapshotSequence));
        }

        ArgumentNullException.ThrowIfNull(filter);
        var allowed = observation switch
        {
            DiscoveryObservation.ControlledChange =>
                filter.Kind is MemoryScanKind.Changed or MemoryScanKind.Increased or MemoryScanKind.Decreased,
            DiscoveryObservation.UnchangedControl => filter.Kind == MemoryScanKind.Unchanged,
            DiscoveryObservation.Other => true,
            _ => false
        };
        if (!allowed)
        {
            throw new ArgumentException("The filter does not describe the claimed observation.", nameof(observation));
        }
    }
}
