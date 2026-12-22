using System.Diagnostics;
using R3Config.Svc;

namespace R3Config.Vm;

// One reading of the running game's session, as published to the dialog.
// Process is the RPCS3 identity (start time and, when known, PID) the reading
// was bound to; default when no process identity was available.
internal sealed record NclLiveTick(
    NclLiveSessionSnapshot Snapshot,
    bool Running,
    bool Ended,
    bool TimedOut,
    NclRunningState Process = default);

// Watches RPCS3.log for the dialog's own game while RPCS3 runs. It belongs to
// one dialog: it reads only that game's log incrementally (never the game
// library or the NCL corpus), waits while the dialog is busy, never overlaps
// itself, and stops when the process exits, the dialog closes or it is
// cancelled. It only reads: no analysis, no settings, no stored state.
// A failing reading is never silent: the dialog is told at once, so evidence
// of the last good reading cannot outlive it. The watch then retries with a
// new reader and gives up after MaxFailures failures in a row.
internal sealed class NclLiveEvidenceMonitor
{
    internal static readonly TimeSpan DefaultInterval = TimeSpan.FromSeconds(2);
    internal static readonly TimeSpan DefaultTimeout = TimeSpan.FromMinutes(15);
    internal const int MaxFailures = 3;

    private readonly INclEvidenceHost _host;
    private readonly Func<(string Serial, string? Version, string LogPath)> _target;
    private readonly Func<bool> _paused;
    private readonly Func<NclLiveTick, bool> _onTick;
    private readonly Action<Exception>? _onFault;
    private readonly TimeSpan _interval;
    private readonly TimeSpan _timeout;
    private CancellationTokenSource? _cts;
    private bool _disposed;

    public NclLiveEvidenceMonitor(
        INclEvidenceHost host,
        Func<(string Serial, string? Version, string LogPath)> target,
        Func<bool> paused,
        Func<NclLiveTick, bool> onTick,
        TimeSpan? interval = null,
        TimeSpan? timeout = null,
        Action<Exception>? onFault = null)
    {
        _host = host;
        _target = target;
        _paused = paused;
        _onTick = onTick;
        _onFault = onFault;
        _interval = interval ?? DefaultInterval;
        _timeout = timeout ?? DefaultTimeout;
    }

    // The loop of the current watch, for tests and for awaiting its end. It
    // always completes successfully: failures are reported, not thrown.
    public Task Loop { get; private set; } = Task.CompletedTask;

    // The last failure of any watch, or null when none failed.
    public Exception? LastFault { get; private set; }

    public bool IsWatching => _cts is not null;

    // Idempotent: one loop at a time.
    public void Start()
    {
        if (_disposed || _cts is not null)
        {
            return;
        }

        var cts = new CancellationTokenSource();
        _cts = cts;
        Loop = WatchAsync(cts);
    }

    // A manual refresh: a new reader, a new timeout, an immediate reading.
    public void Restart()
    {
        Stop();
        Start();
    }

    public void Stop()
    {
        var cts = _cts;
        _cts = null;
        if (cts is null)
        {
            return;
        }

        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    // Final: no further Start is honored. The loop disposes its own token.
    public void Shutdown()
    {
        _disposed = true;
        Stop();
    }

    private async Task WatchAsync(CancellationTokenSource owner)
    {
        var token = owner.Token;
        var watch = new Watch();
        var failures = 0;

        try
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    if (!_paused() && !await ReadOnceAsync(watch, token))
                    {
                        return;
                    }

                    failures = 0;
                }
                catch (Exception ex) when (!token.IsCancellationRequested)
                {
                    // The next reading starts from a new reader: nothing of
                    // the failed one is trusted.
                    watch.Reader = null;
                    Report(ex);
                    if (++failures >= MaxFailures)
                    {
                        return;
                    }
                }

                await Task.Delay(_interval, token);
            }
        }
        catch (Exception) when (token.IsCancellationRequested)
        {
            // Stopped or closed: whatever the abandoned reading was doing no
            // longer concerns the dialog.
        }
        finally
        {
            if (ReferenceEquals(_cts, owner))
            {
                _cts = null;
            }

            owner.Dispose();
        }
    }

    // One reading and its tick. False ends the watch.
    private async Task<bool> ReadOnceAsync(Watch watch, CancellationToken token)
    {
        var run = _host.QueryRunning();
        if (!run.Running && !watch.WasRunning)
        {
            // Nothing to watch: RPCS3 is not running and never was during this
            // watch. Post-exit analysis is the refresh command's job.
            return false;
        }

        var identity = run.Running ? run : watch.LastRun;
        NclLiveSessionSnapshot snapshot;
        if (identity.StartedUtc is null)
        {
            watch.Reader = null;
            snapshot = new NclLiveSessionSnapshot(
                NclLiveSessionState.UnboundProcess, null, null, [], [], false, 0);
        }
        else
        {
            var target = _target();
            var key = string.Join(
                '|',
                target.LogPath,
                target.Serial,
                target.Version,
                identity.ProcessId,
                identity.StartedUtc.Value.Ticks);
            if (watch.Reader is null || key != watch.ReaderKey)
            {
                watch.Reader = new NclLiveSessionReader(
                    target.LogPath,
                    target.Serial,
                    target.Version,
                    identity.StartedUtc);
                watch.ReaderKey = key;
            }

            var current = watch.Reader;
            snapshot = await Task.Run(() => current.Update(token), token);
        }

        watch.LastRun = run;
        token.ThrowIfCancellationRequested();

        var ended = watch.WasRunning && !run.Running;
        var timedOut = !ended && watch.Clock.Elapsed >= _timeout;
        var keepGoing = _onTick(new NclLiveTick(
            snapshot,
            run.Running,
            ended,
            timedOut,
            identity));
        watch.WasRunning = run.Running;
        return keepGoing && !ended && !timedOut;
    }

    private void Report(Exception fault)
    {
        LastFault = fault;
        try
        {
            _onFault?.Invoke(fault);
        }
        catch (Exception ex)
        {
            // The dialog could not finish showing the failure. It withdraws
            // its evidence before anything that can throw; keep both causes.
            LastFault = new AggregateException(fault, ex);
        }
    }

    private sealed class Watch
    {
        public NclLiveSessionReader? Reader { get; set; }

        public string? ReaderKey { get; set; }

        public NclRunningState LastRun { get; set; }

        public bool WasRunning { get; set; }

        public Stopwatch Clock { get; } = Stopwatch.StartNew();
    }
}
