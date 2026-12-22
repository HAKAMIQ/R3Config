using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Serialization;
using R3Config.Svc.Discovery;

namespace R3Config.PineHelper;

// A watch round: the value's guest address and width, and the stores R3-C
// found for it (address and the word the analysed code holds there).
// End: "shutdown" stops emulation gracefully (GDB 'k' = Emu.GracefulShutdown,
// rpcs3 GDB.cpp:832). "resume" (session mode only) removes every breakpoint
// and lets the game run on while the helper stays connected: the stub has no
// detach ('D' is unanswered) and a client that leaves kills its thread.
// ConfirmPerStore: target writes single-stepped per store to read what landed.
public sealed record GdbWatchPlan(
    int Port,
    uint Target,
    int Width,
    IReadOnlyList<GdbWatchCandidate> Candidates,
    int Seconds,
    string End,
    int MismatchesBeforeDisarm = 8,
    int MaxStopsPerStore = 64,
    int MaxStops = 4096,
    int ConfirmPerStore = 2);

public sealed record GdbWatchCandidate(uint Address, uint Word);

public sealed record GdbWatchEvidence(
    string Verdict,
    IReadOnlyList<PpuWriterEvidence> Writers,
    IReadOnlyList<PpuWriterEvidence> Others,
    int Stops,
    int Armed,
    double Seconds,
    double MeanStopMs,
    string End,
    PpuUnexplainedChanges? Unexplained = null,
    int StepsTried = 0,
    int StepsLanded = 0,
    ulong? ValueBefore = null,
    ulong? ValueAfter = null);

// Progress of a running round, for the window: stops so far, stores still
// armed, writes of the value seen, seconds gone and seconds planned.
public sealed record GdbWatchProgress(int Stops, int Armed, int TargetWrites, double Seconds, int Planned);

// One line of the session protocol on stdout.
public sealed record GdbSessionLine(string Kind, GdbWatchEvidence? Result = null, GdbWatchProgress? Progress = null, string? Error = null, int Code = 0);

[JsonSourceGenerationOptions(WriteIndented = false, UseStringEnumConverter = true)]
[JsonSerializable(typeof(GdbWatchPlan))]
[JsonSerializable(typeof(GdbWatchEvidence))]
[JsonSerializable(typeof(GdbSessionLine))]
internal sealed partial class GdbJson : JsonSerializerContext;

// Remote serial protocol client for the RPCS3 GDB stub (rpcs3/Emu/GDB.cpp at
// 5a561078). Loopback only. It sends only what the allowlist names: it can
// read registers and memory, set or clear execution breakpoints, continue or step, never
// write guest memory or registers (no M, X, G, P).
public sealed partial class GdbClient : IAsyncDisposable
{
    private readonly TcpClient _tcp;
    private readonly NetworkStream _stream;
    private readonly byte[] _one = new byte[1];

    // How long the stub may take for one acknowledge or reply. A stub whose
    // thread is gone still accepts TCP connections but never answers.
    private static readonly TimeSpan ReplyLimit = TimeSpan.FromSeconds(10);

    private GdbClient(TcpClient tcp)
    {
        _tcp = tcp;
        _stream = tcp.GetStream();
    }

    public static async Task<GdbClient> ConnectAsync(int port, TimeSpan timeout, CancellationToken cancel)
    {
        if (port is <= 0 or > 65535)
        {
            throw new PinePlanException("The GDB port is out of range.");
        }

        var end = DateTime.UtcNow + timeout;
        while (true)
        {
            var tcp = new TcpClient(AddressFamily.InterNetwork) { NoDelay = true };
            try
            {
                await tcp.ConnectAsync(IPAddress.Loopback, port, cancel).ConfigureAwait(false);
                return new GdbClient(tcp);
            }
            catch (SocketException ex)
            {
                tcp.Dispose();
                if (DateTime.UtcNow >= end)
                {
                    throw new PineUnavailableException("No GDB server is listening on the loopback port.", ex);
                }

                await Task.Delay(250, cancel).ConfigureAwait(false);
            }
        }
    }

    // Whole-packet match: no memory or register write, no other breakpoint type.
    public static bool IsAllowed(string command) => AllowedPacket().IsMatch(command);

    [System.Text.RegularExpressions.GeneratedRegex(@"^(?:qSupported|\?|qfThreadInfo|qC|g|k|vCont;[cs]|H[gc][0-9a-fA-F]{1,16}|p[0-9a-fA-F]{1,2}|m[0-9a-fA-F]{1,8},[0-9a-fA-F]{1,4}|[Zz]0,[0-9a-fA-F]{1,8},4)$")]
    private static partial System.Text.RegularExpressions.Regex AllowedPacket();

    // A cancel counts before the packet is sent, never between a packet and its
    // reply: the stub reads the next byte as the acknowledge of its reply and
    // drops the client on anything but '+' or '-' (GDB.cpp send_cmd_ack).
    public async Task<string> CommandAsync(string command, CancellationToken cancel)
    {
        await SendAsync(command, cancel).ConfigureAwait(false);
        using var limit = new CancellationTokenSource(ReplyLimit);
        try
        {
            return await ReadPacketAsync(limit.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex)
        {
            throw new PineUnavailableException("The GDB server stopped answering.", ex);
        }
    }

    // Sends a packet and waits for the stub's '+'.
    public async Task SendAsync(string command, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        if (!IsAllowed(command))
        {
            throw new InvalidOperationException($"The command '{command}' is not on the read-only allowlist.");
        }

        var body = Encoding.ASCII.GetBytes(command);
        var sum = 0;
        foreach (var b in body)
        {
            sum = (sum + b) & 0xFF;
        }

        var frame = Encoding.ASCII.GetBytes($"${command}#{sum:x2}");
        using var limit = new CancellationTokenSource(ReplyLimit);
        try
        {
            await _stream.WriteAsync(frame, limit.Token).ConfigureAwait(false);
            int ack;
            while ((ack = await ReadByteAsync(limit.Token).ConfigureAwait(false)) != '+')
            {
                if (ack == '-')
                {
                    throw new PineProtocolException("The GDB server rejected a packet.");
                }
            }
        }
        catch (OperationCanceledException ex)
        {
            throw new PineUnavailableException("The GDB server stopped answering.", ex);
        }
    }

    // Stops a running game and returns with the stream in step. A breakpoint may
    // stop the game just before the interrupt arrives. The stub then takes the
    // next byte as the acknowledge of its stop, so a '+' goes first: it
    // acknowledges that stop, and a running stub ignores it (wait_with_interrupts).
    // The late 0x03 is then answered as an unknown command with an empty packet,
    // which the qC reply flushes.
    public async Task InterruptAsync(CancellationToken cancel)
    {
        await _stream.WriteAsync(new byte[] { (byte)'+', 0x03 }, cancel).ConfigureAwait(false);
        await ReadPacketAsync(cancel).ConfigureAwait(false);
        var reply = await CommandAsync("qC", CancellationToken.None).ConfigureAwait(false);
        while (!reply.StartsWith("QC", StringComparison.Ordinal))
        {
            reply = await ReadPacketAsync(cancel).ConfigureAwait(false);
        }
    }

    // The cancel ends the wait for a packet, never the middle of one.
    public async Task<string> ReadPacketAsync(CancellationToken cancel)
    {
        while (await ReadByteAsync(cancel).ConfigureAwait(false) != '$')
        {
        }

        using var limit = new CancellationTokenSource(ReplyLimit);
        try
        {
            return await ReadBodyAsync(limit.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex)
        {
            throw new PineUnavailableException("The GDB server stopped inside a packet.", ex);
        }
    }

    private async Task<string> ReadBodyAsync(CancellationToken cancel)
    {
        var data = new List<byte>();
        var sum = 0;
        int c;
        while ((c = await ReadByteAsync(cancel).ConfigureAwait(false)) != '#')
        {
            sum = (sum + c) & 0xFF;
            data.Add((byte)c);
            if (data.Count > 1 << 20)
            {
                throw new PineProtocolException("A GDB packet exceeds its size limit.");
            }
        }

        var check = new[] { (char)await ReadByteAsync(cancel).ConfigureAwait(false), (char)await ReadByteAsync(cancel).ConfigureAwait(false) };
        if (!int.TryParse(check, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var expected) || expected != sum)
        {
            throw new PineProtocolException("A GDB packet failed its checksum.");
        }

        await _stream.WriteAsync("+"u8.ToArray(), cancel).ConfigureAwait(false);
        var output = new List<byte>(data.Count);
        for (var i = 0; i < data.Count; i++)
        {
            output.Add(data[i] == '}' && i + 1 < data.Count ? (byte)(data[++i] ^ 0x20) : data[i]);
        }

        return Encoding.ASCII.GetString(output.ToArray());
    }

    public async Task<byte[]?> ReadMemoryAsync(uint address, int size, CancellationToken cancel)
    {
        var reply = await CommandAsync($"m{address:x},{size:x}", cancel).ConfigureAwait(false);
        return reply.Length == size * 2 && !reply.StartsWith('E') ? Convert.FromHexString(reply) : null;
    }

    // 'g' (GDB.cpp cmd_read_all_registers): 32 GPRs and 32 FPRs of 16 hex digits
    // each, then pc, msr, cr, lr, ctr, xer, fpscr.
    public async Task<(ulong[] Gprs, ulong[] Fprs, uint Pc)> ReadRegistersAsync(CancellationToken cancel)
    {
        var reply = await CommandAsync("g", cancel).ConfigureAwait(false);
        if (reply.Length < 65 * 16)
        {
            throw new PineProtocolException("The register reply is too short.");
        }

        var gprs = new ulong[32];
        var fprs = new ulong[32];
        for (var i = 0; i < 32; i++)
        {
            gprs[i] = ulong.Parse(reply.AsSpan(i * 16, 16), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            fprs[i] = ulong.Parse(reply.AsSpan((32 + i) * 16, 16), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        }

        var pc = ulong.Parse(reply.AsSpan(64 * 16, 16), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        return (gprs, fprs, checked((uint)pc));
    }

    private async Task<int> ReadByteAsync(CancellationToken cancel)
    {
        if (await _stream.ReadAsync(_one, cancel).ConfigureAwait(false) != 1)
        {
            throw new PineUnavailableException("The GDB server closed the connection.");
        }

        return _one[0];
    }

    public ValueTask DisposeAsync()
    {
        _tcp.Dispose();
        return ValueTask.CompletedTask;
    }
}

// One connection to the stub for a whole boot. Connecting pauses emulation
// (GDB.cpp operator()). Rounds run on it one after another; between rounds the
// game either runs with no breakpoint (Resume) or the session ends with 'k'.
public sealed class GdbWatchConnection : IAsyncDisposable
{
    private static readonly TimeSpan StepLimit = TimeSpan.FromSeconds(5);
    private readonly GdbClient _gdb;
    private readonly HashSet<uint> _armed = [];
    private bool _running;
    private bool _stepBroken;
    private bool _ended;

    private GdbWatchConnection(GdbClient gdb) => _gdb = gdb;

    public static async Task<GdbWatchConnection> OpenAsync(int port, TimeSpan timeout, CancellationToken cancel)
    {
        var gdb = await GdbClient.ConnectAsync(port, timeout, cancel).ConfigureAwait(false);
        try
        {
            await gdb.CommandAsync("qSupported", cancel).ConfigureAwait(false);
            return new GdbWatchConnection(gdb);
        }
        catch
        {
            await gdb.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public bool Running => _running;

    // Arms the plan's stores, lets the game run until the deadline, the stop
    // budget or a cancel, then leaves it paused with no breakpoint set.
    public async Task<GdbWatchEvidence> RoundAsync(GdbWatchPlan plan, IProgress<GdbWatchProgress>? progress, CancellationToken cancel)
    {
        if (plan.Candidates is not { Count: > 0 and <= 4096 } || plan.Seconds is <= 0 or > 3600 || plan.End is not ("shutdown" or "resume") ||
            plan.ConfirmPerStore is < 0 or > 8)
        {
            throw new PinePlanException("A watch needs 1 to 4096 candidates, 1 to 3600 seconds, the end shutdown or resume and at most 8 confirmations.");
        }

        if (_ended)
        {
            throw new PineUnavailableException("The session has ended.");
        }

        var watch = new PpuWriteWatch(plan.Candidates.Select(c => (c.Address, c.Word)), plan.Target, plan.Width,
            new PpuWatchLimits(plan.MismatchesBeforeDisarm, plan.MaxStopsPerStore, plan.MaxStops));
        await PauseAsync(cancel).ConfigureAwait(false);
        var started = DateTime.UtcNow;
        double stopMs = 0;
        int tried = 0, landed = 0, targetWrites = 0;
        ulong? before = null, after = null;
        var stepOutstanding = false;
        try
        {
            // The code must be the analysed code: every candidate word is read back first.
            foreach (var c in plan.Candidates)
            {
                var bytes = await _gdb.ReadMemoryAsync(c.Address, 4, cancel).ConfigureAwait(false);
                if (bytes is null || BinaryPrimitives.ReadUInt32BigEndian(bytes) != c.Word)
                {
                    throw new PineIdentityException($"The code at 0x{c.Address:X8} is not the analysed code.");
                }
            }

            var first = await _gdb.ReadMemoryAsync(plan.Target, plan.Width, cancel).ConfigureAwait(false);
            before = Value(first);
            watch.ObserveValue(first);
            foreach (var address in watch.Armed)
            {
                if (await _gdb.CommandAsync($"Z0,{address:x},4", cancel).ConfigureAwait(false) != "OK")
                {
                    throw new PineProtocolException("The emulator refused an execution breakpoint (it needs the PPU interpreter).");
                }

                _armed.Add(address);
            }

            started = DateTime.UtcNow;
            var deadline = started.AddSeconds(plan.Seconds);
            var reported = DateTime.MinValue;
            var haveStop = false;
            while (!watch.Exhausted && DateTime.UtcNow < deadline)
            {
                if (!haveStop)
                {
                    await _gdb.SendAsync("vCont;c", cancel).ConfigureAwait(false);
                    _running = true;
                    using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancel);
                    wait.CancelAfter(deadline - DateTime.UtcNow);
                    try
                    {
                        await _gdb.ReadPacketAsync(wait.Token).ConfigureAwait(false);
                        _running = false;
                    }
                    catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
                    {
                        break;
                    }
                }

                haveStop = false;
                var t0 = DateTime.UtcNow;
                var (thread, gprs, fprs, pc) = await StoppedAsync(cancel).ConfigureAwait(false);
                if (!_armed.Contains(pc))
                {
                    // The end of a single step that another thread's stop overtook.
                    if (stepOutstanding)
                    {
                        stepOutstanding = false;
                        continue;
                    }

                    throw new PineIdentityException($"The emulator stopped at 0x{pc:X8}, which is not armed.");
                }

                var word = await _gdb.ReadMemoryAsync(pc, 4, cancel).ConfigureAwait(false)
                           ?? throw new PineProtocolException("The word at the stop could not be read.");
                var op = PpuDecoder.Decode(pc, word);
                var hasEa = op.TryGuestAddress(gprs, out var ea);
                byte[]? old = hasEa ? await _gdb.ReadMemoryAsync(ea, plan.Width, cancel).ConfigureAwait(false) : null;
                var current = hasEa && ea == plan.Target ? old : await _gdb.ReadMemoryAsync(plan.Target, plan.Width, cancel).ConfigureAwait(false);
                var onTarget = hasEa && ea == plan.Target;
                if (watch.Observe(new PpuWriteStop(pc, BinaryPrimitives.ReadUInt32BigEndian(word), gprs, fprs, old, current)) && _armed.Remove(pc))
                {
                    await _gdb.CommandAsync($"z0,{pc:x},4", cancel).ConfigureAwait(false);
                }

                if (onTarget)
                {
                    targetWrites++;
                }

                // Single-step the store and read what it really left.
                if (onTarget && !_stepBroken && watch.NeedsConfirmation(pc, plan.ConfirmPerStore))
                {
                    tried++;
                    var (stepped, next) = await StepAsync(thread, pc, plan, cancel).ConfigureAwait(false);
                    if (stepped is { } written)
                    {
                        landed++;
                        watch.ConfirmWrite(pc, written);
                    }
                    else if (next is { } other)
                    {
                        // Another thread stopped first; our step is still pending.
                        stepOutstanding = true;
                        haveStop = _armed.Contains(other);
                    }
                }

                stopMs += (DateTime.UtcNow - t0).TotalMilliseconds;
                if (progress is not null && (DateTime.UtcNow - reported).TotalMilliseconds >= 250)
                {
                    reported = DateTime.UtcNow;
                    progress.Report(new GdbWatchProgress(watch.Result().Stops, _armed.Count, targetWrites, Math.Round((reported - started).TotalSeconds, 1), plan.Seconds));
                }
            }
        }
        finally
        {
            // Whatever ended the round (deadline, cancel, an identity or protocol
            // error), the game is paused and no breakpoint outlives it.
            await DisarmAsync().ConfigureAwait(false);
        }

        if (!_ended)
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try
            {
                var last = await _gdb.ReadMemoryAsync(plan.Target, plan.Width, limit.Token).ConfigureAwait(false);
                after = Value(last);
                watch.ObserveValue(last);
            }
            catch (Exception ex) when (ex is OperationCanceledException or PineProtocolException or PineUnavailableException or IOException)
            {
            }
        }

        var seconds = (DateTime.UtcNow - started).TotalSeconds;
        var result = watch.Result();
        return new GdbWatchEvidence(result.Verdict.ToString(), result.Writers, result.Others, result.Stops, plan.Candidates.Count,
            Math.Round(seconds, 2), result.Stops == 0 ? 0 : Math.Round(stopMs / result.Stops, 2), plan.End, result.Unexplained, tried, landed, before, after);
    }

    // The game runs on with no breakpoint; the connection stays open.
    public async Task ResumeAsync(CancellationToken cancel)
    {
        if (_ended || _running)
        {
            return;
        }

        await DisarmAsync().ConfigureAwait(false);
        await _gdb.SendAsync("vCont;c", cancel).ConfigureAwait(false);
        _running = true;
    }

    // Lets the game run on and holds the connection, silent, until the emulator
    // closes it. Leaving instead would cost the user a processor core: the stub's
    // wait loop spins on a closed socket (GDB.cpp wait_with_interrupts; measured
    // on the official build: one CPU second per second). Never throws.
    public async Task ParkAsync()
    {
        try
        {
            while (!_ended)
            {
                await ResumeAsync(CancellationToken.None).ConfigureAwait(false);
                await _gdb.ReadPacketAsync(CancellationToken.None).ConfigureAwait(false);
                _running = false;
            }
        }
        catch (Exception ex) when (ex is PineUnavailableException or PineProtocolException or IOException or SocketException)
        {
            _ended = true;
        }
    }

    // Pauses, removes every breakpoint and ends the game with 'k'. Never throws:
    // a connection already gone leaves nothing to clean.
    public async Task ShutdownAsync()
    {
        if (_ended)
        {
            return;
        }

        await DisarmAsync().ConfigureAwait(false);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            await _gdb.SendAsync("k", limit.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or PineUnavailableException or PineProtocolException or IOException or SocketException)
        {
        }

        _ended = true;
    }

    public async ValueTask DisposeAsync() => await _gdb.DisposeAsync().ConfigureAwait(false);

    private async Task PauseAsync(CancellationToken cancel)
    {
        if (!_running)
        {
            return;
        }

        // Once sent, the interrupt is followed to its end: cancelling here would
        // leave the stream out of step.
        cancel.ThrowIfCancellationRequested();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            await _gdb.InterruptAsync(limit.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex)
        {
            throw new PineUnavailableException("The game did not pause in time.", ex);
        }

        _running = false;
    }

    private async Task DisarmAsync()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            await PauseAsync(limit.Token).ConfigureAwait(false);
            foreach (var address in _armed.ToArray())
            {
                await _gdb.CommandAsync($"z0,{address:x},4", limit.Token).ConfigureAwait(false);
                _armed.Remove(address);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or PineUnavailableException or PineProtocolException or IOException or SocketException)
        {
            // The connection is gone or stuck: the stub's thread is lost with it,
            // and the caller reports the error it already has.
            _ended = true;
        }
    }

    private async Task<(string Thread, ulong[] Gprs, ulong[] Fprs, uint Pc)> StoppedAsync(CancellationToken cancel)
    {
        var thread = (await _gdb.CommandAsync("qC", cancel).ConfigureAwait(false)).AsSpan(2).ToString();
        await _gdb.CommandAsync("Hg" + thread, cancel).ConfigureAwait(false);
        var (gprs, fprs, pc) = await _gdb.ReadRegistersAsync(cancel).ConfigureAwait(false);
        return (thread, gprs, fprs, pc);
    }

    // vCont;s on the stopped thread (GDB.cpp cmd_vcont: dbg_step, then a stop
    // once its pc moved). Landed: the same thread at pc + 4, then the value is
    // read. Else the pc where something else stopped, or null.
    private async Task<(byte[]? Written, uint? Other)> StepAsync(string thread, uint pc, GdbWatchPlan plan, CancellationToken cancel)
    {
        if (await _gdb.CommandAsync("Hc" + thread, cancel).ConfigureAwait(false) != "OK")
        {
            _stepBroken = true;
            return (null, null);
        }

        await _gdb.SendAsync("vCont;s", cancel).ConfigureAwait(false);
        _running = true;
        using (var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel))
        {
            limit.CancelAfter(StepLimit);
            try
            {
                await _gdb.ReadPacketAsync(limit.Token).ConfigureAwait(false);
                _running = false;
            }
            catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
            {
                // No stop came back: this stub does not step here. Stop asking.
                _stepBroken = true;
                await PauseAsync(cancel).ConfigureAwait(false);
            }
        }

        var (now, _, _, at) = await StoppedAsync(cancel).ConfigureAwait(false);
        if (now == thread && at == pc + 4)
        {
            return (await _gdb.ReadMemoryAsync(plan.Target, plan.Width, cancel).ConfigureAwait(false), null);
        }

        return (null, at);
    }

    private static ulong? Value(byte[]? bytes) => bytes switch
    {
        { Length: 1 } b => b[0],
        { Length: 2 } b => BinaryPrimitives.ReadUInt16BigEndian(b),
        { Length: 4 } b => BinaryPrimitives.ReadUInt32BigEndian(b),
        { Length: 8 } b => BinaryPrimitives.ReadUInt64BigEndian(b),
        _ => null
    };
}

public static class GdbWatchSession
{
    // One round, then 'k' (the single-shot contract of --write-watch).
    public static async Task<GdbWatchEvidence> RunAsync(GdbWatchPlan plan, CancellationToken cancel)
    {
        if (plan.End is not "shutdown")
        {
            // A client that leaves kills the stub's thread and can leave the game paused (R3Diag synth3);
            // a running game is left only by a session that stays connected (--watch-session).
            throw new PinePlanException("A single watch ends with shutdown; use a session to keep the game running.");
        }

        await using var connection = await GdbWatchConnection.OpenAsync(plan.Port, TimeSpan.FromSeconds(60), cancel).ConfigureAwait(false);
        try
        {
            return await connection.RoundAsync(plan, null, cancel).ConfigureAwait(false);
        }
        finally
        {
            await connection.ShutdownAsync().ConfigureAwait(false);
        }
    }
}
