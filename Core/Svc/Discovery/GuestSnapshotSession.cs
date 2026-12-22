namespace R3Config.Svc.Discovery;

// Reads the requested ranges once. It returns everything or throws
// GuestSnapshotException; it never writes and never keeps memory on disk.
public interface IGuestSnapshotReader
{
    Task<GuestSnapshotData> ReadAsync(GuestSnapshotRequest request, bool synthetic, CancellationToken cancellationToken);
}

// Names the boot that is running now, or null when none is identified. PINE
// cannot tell two boots of one game apart; this can.
public interface IGuestBootProbe
{
    Task<GuestBootObservation?> ObserveAsync(CancellationToken cancellationToken);
}

// The owner's explicit decision to read a real emulator. Without it a Field
// session refuses before it looks for a process, a log or a server.
public sealed class GuestFieldAuthorization
{
    public const string Phrase = "OWNER-AUTHORIZED-READ-ONLY-FIELD-SESSION";

    private GuestFieldAuthorization()
    {
    }

    public static GuestFieldAuthorization? FromOwner(string? phrase) =>
        string.Equals(phrase, Phrase, StringComparison.Ordinal) ? new GuestFieldAuthorization() : null;
}

// The identity bridge between the read-only PINE helper and Cheat Discovery.
// Every snapshot is bound to the boot seen directly before and after it was
// read. A changed boot raises Generation, and every earlier snapshot stops
// being current. One acquisition runs at a time.
public sealed class GuestSnapshotSession
{
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(60);

    private readonly object _gate = new();
    private readonly IGuestSnapshotReader _reader;
    private readonly IGuestBootProbe _probe;
    private readonly GuestFieldAuthorization? _authorization;
    private readonly TimeSpan _timeout;
    private GuestBootIdentity? _boot;
    private int _generation;
    private int _sequence;
    private bool _acquiring;

    public GuestSnapshotSession(
        IGuestSnapshotReader reader,
        IGuestBootProbe probe,
        GuestSnapshotRequest request,
        CheatProvenance provenance,
        GuestFieldAuthorization? authorization = null,
        TimeSpan? timeout = null)
    {
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentNullException.ThrowIfNull(probe);
        GuestSnapshotRules.Validate(request);
        _reader = reader;
        _probe = probe;
        Request = request with { Ranges = request.Ranges.ToArray() };
        Provenance = provenance;
        _authorization = authorization;
        _timeout = timeout ?? DefaultTimeout;
    }

    public CheatProvenance Provenance { get; }

    public GuestSnapshotRequest Request { get; }

    public int Generation
    {
        get
        {
            lock (_gate)
            {
                return _generation;
            }
        }
    }

    // False once its boot changed, stopped or was invalidated.
    public bool IsCurrent(GuestSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        return IsCurrent(snapshot.Mark);
    }

    public bool IsCurrent(GuestSessionMark mark)
    {
        ArgumentNullException.ThrowIfNull(mark);
        lock (_gate)
        {
            return mark.Generation == _generation && mark.Boot == _boot;
        }
    }

    public void Invalidate()
    {
        lock (_gate)
        {
            _generation++;
            _boot = null;
        }
    }

    // previous: the snapshot this one refines, or null for a first scan. When
    // its boot is gone nothing is read and SessionChanged is thrown.
    public Task<GuestSnapshot> AcquireAsync(GuestSnapshot? previous, CancellationToken cancellationToken) =>
        AcquireAsync(Request, previous?.Mark, cancellationToken);

    // Other ranges of the same game: one batch of a sweep. It obeys the same
    // limits and makes the same checks as any snapshot.
    public Task<GuestSnapshot> AcquireAsync(
        IReadOnlyList<GuestScanRange> ranges, GuestSessionMark? previous, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ranges);
        return AcquireAsync(Request with { Ranges = [.. ranges] }, previous, cancellationToken);
    }

    // Part of the executable's code with the helper's hash of the whole code
    // segment, for PpuCodeReader. The same limits, authorization and boot
    // checks as any snapshot.
    public Task<GuestSnapshot> AcquireCodeAsync(
        IReadOnlyList<GuestScanRange> ranges, GuestScanRange code, GuestSessionMark? previous, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ranges);
        return AcquireAsync(Request with { Ranges = [.. ranges], Code = code }, previous, cancellationToken);
    }

    private async Task<GuestSnapshot> AcquireAsync(
        GuestSnapshotRequest wanted, GuestSessionMark? previous, CancellationToken cancellationToken)
    {
        GuestSnapshotRules.Validate(wanted);
        if (Provenance != CheatProvenance.SyntheticFixture && _authorization is null)
        {
            throw new GuestSnapshotException(
                GuestSnapshotError.FieldNotAuthorized, "Reading a real emulator needs the owner's explicit authorization.");
        }

        lock (_gate)
        {
            if (_acquiring)
            {
                throw new InvalidOperationException("A snapshot is already being acquired.");
            }

            _acquiring = true;
        }

        using var request = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        request.CancelAfter(_timeout);
        try
        {
            return await AcquireCoreAsync(wanted, previous, request.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new GuestSnapshotException(GuestSnapshotError.TimedOut, "The snapshot did not complete in time; nothing is kept.");
        }
        catch (GuestSnapshotException ex) when (ex.Error is
            GuestSnapshotError.NoRunningBoot or GuestSnapshotError.BootChanged or
            GuestSnapshotError.IdentityMismatch or GuestSnapshotError.ProvenanceMismatch)
        {
            Invalidate();
            throw;
        }
        finally
        {
            lock (_gate)
            {
                _acquiring = false;
            }
        }
    }

    private async Task<GuestSnapshot> AcquireCoreAsync(GuestSnapshotRequest wanted, GuestSessionMark? previous, CancellationToken token)
    {
        // The probe may belong to a UI thread, so its context is kept.
        var before = await ObserveAsync(token);
        int generation;
        lock (_gate)
        {
            if (_boot is not null && _boot != before.Boot)
            {
                _generation++;
            }

            _boot = before.Boot;
            generation = _generation;
        }

        if (previous is not null && !IsCurrent(previous))
        {
            throw new GuestSnapshotException(GuestSnapshotError.SessionChanged, "The earlier snapshot belongs to another boot.");
        }

        var data = await _reader.ReadAsync(wanted, Provenance == CheatProvenance.SyntheticFixture, token);
        try
        {
            return await AcceptAsync(wanted, data, before, generation, token);
        }
        catch
        {
            data.Memory?.Dispose();
            throw;
        }
    }

    private async Task<GuestSnapshot> AcceptAsync(
        GuestSnapshotRequest wanted, GuestSnapshotData data, GuestBootObservation before, int generation, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (data.Game != Request.Game)
        {
            throw new GuestSnapshotException(
                GuestSnapshotError.IdentityMismatch, "The memory belongs to another game, version or executable.");
        }

        if (GuestSnapshotRules.IsSyntheticServer(data.ServerVersion) != (Provenance == CheatProvenance.SyntheticFixture))
        {
            throw new GuestSnapshotException(GuestSnapshotError.ProvenanceMismatch, "The server is not of the declared provenance.");
        }

        GuestSnapshotRules.CheckCoverage(wanted, data);
        var after = await ObserveAsync(token);
        if (after != before)
        {
            throw new GuestSnapshotException(
                GuestSnapshotError.BootChanged, "The game was restarted while its memory was read; nothing is kept.");
        }

        token.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (generation != _generation)
            {
                throw new GuestSnapshotException(
                    GuestSnapshotError.SessionChanged, "The session was invalidated while its memory was read.");
            }

            return new GuestSnapshot(before, data, Provenance, generation, ++_sequence);
        }
    }

    private async Task<GuestBootObservation> ObserveAsync(CancellationToken token)
    {
        var boot = await _probe.ObserveAsync(token) ??
            throw new GuestSnapshotException(GuestSnapshotError.NoRunningBoot, "No running boot of this game is identified.");
        return boot.Game == Request.Game
            ? boot
            : throw new GuestSnapshotException(
                GuestSnapshotError.IdentityMismatch, "Another game, version or executable is running.");
    }
}

// The running boot as RPCS3.log and the emulator process describe it. The log
// is read once and then only where it grew; the reader starts over when the
// bytes it already read are no longer there.
public sealed class GuestLogBootProbe : IGuestBootProbe
{
    private readonly string _logPath;
    private readonly string _serial;
    private readonly string _appVersion;
    private readonly Func<(int? ProcessId, DateTime StartedUtc)?> _process;
    private readonly object _gate = new();
    private (DateTime StartedUtc, NclLiveSessionReader Log)? _reader;

    public GuestLogBootProbe(
        string logPath,
        string serial,
        string appVersion,
        Func<(int? ProcessId, DateTime StartedUtc)?> process)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(logPath);
        ArgumentNullException.ThrowIfNull(process);
        _logPath = logPath;
        _serial = serial;
        _appVersion = appVersion;
        _process = process;
    }

    public async Task<GuestBootObservation?> ObserveAsync(CancellationToken cancellationToken)
    {
        if (_process() is not { } process)
        {
            return null;
        }

        var log = await Task.Run(
            () =>
            {
                lock (_gate)
                {
                    if (_reader?.StartedUtc != process.StartedUtc)
                    {
                        _reader = (process.StartedUtc, new NclLiveSessionReader(_logPath, _serial, _appVersion, process.StartedUtc));
                    }

                    return _reader.Value.Log.Update(cancellationToken);
                }
            },
            cancellationToken);
        return log.State == NclLiveSessionState.Verified && !log.SessionStopped &&
               log.BootOffset is { } offset && log.BootRecordSha256 is { } record &&
               log.PpuHashes.Count > 0
            ? new GuestBootObservation(
                new GuestGameKey(_serial, _appVersion, log.PpuHashes[0].ToLowerInvariant()),
                new GuestBootIdentity(process.ProcessId, process.StartedUtc, offset, record))
            : null;
    }
}
