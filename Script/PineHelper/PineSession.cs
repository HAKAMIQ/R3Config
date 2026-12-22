using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using R3Config.Mdl;
using R3Config.Svc;

namespace R3Config.PineHelper;

// One read-only evidence session (PINE-HELPER-CONTRACT.md sections 3-6):
// loopback only, identity before and after every batch group, bounded batches,
// no write command, no image bytes in the result.
public sealed partial class PineSession
{
    private const int Read64PerWord = 8;

    private readonly NetworkStream _stream;
    private readonly PinePlan _plan;
    private readonly PineLimits _limits;
    private readonly CancellationToken _session;
    private int _batches;
    private int _sinceIdentity;
    private int _identityChecks;
    private int _matchesInCode;
    private PineIdentity? _first;
    private string? _version;
    private bool _alwaysPaused = true;

    private PineSession(NetworkStream stream, PinePlan plan, PineLimits limits, CancellationToken session)
    {
        _stream = stream;
        _plan = plan;
        _limits = limits;
        _session = session;
    }

    public static Task<PineEvidence> CollectAsync(PinePlan plan, PineLimits limits, CancellationToken cancel)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(limits);
        PinePlanValidator.Validate(plan, limits);
        return ConnectAsync(plan, limits, session => session.RunAsync(), cancel);
    }

    private static async Task<TResult> ConnectAsync<TResult>(
        PinePlan plan, PineLimits limits, Func<PineSession, Task<TResult>> run, CancellationToken cancel)
    {
        PinePlanValidator.ValidateLimits(limits);
        using var session = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        session.CancelAfter(limits.SessionDeadline);
        using var client = new TcpClient(AddressFamily.InterNetwork) { NoDelay = true };
        try
        {
            using var connect = CancellationTokenSource.CreateLinkedTokenSource(session.Token);
            connect.CancelAfter(limits.ConnectTimeout);
            await client.ConnectAsync(IPAddress.Loopback, plan.Port, connect.Token).ConfigureAwait(false);
        }
        catch (SocketException ex)
        {
            throw new PineUnavailableException($"No PINE server on 127.0.0.1:{plan.Port} ({ex.SocketErrorCode}).", ex);
        }
        catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
        {
            throw new PineUnavailableException($"Connecting to 127.0.0.1:{plan.Port} timed out.");
        }

        await using var stream = client.GetStream();
        try
        {
            return await run(new PineSession(stream, plan, limits, session.Token)).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
        {
            throw new PineLimitException("The PINE session deadline passed; no evidence is kept.");
        }
    }

    private async Task<PineEvidence> RunAsync()
    {
        var before = await IdentityAsync().ConfigureAwait(false);
        var codeEnd = (ulong)_plan.CodeStart + _plan.CodeSize;
        var windows = _plan.Finds.Select(PinePlanValidator.Window).ToArray();
        var pages = new SortedSet<uint>();
        AddPages(pages, _plan.CodeStart, codeEnd);
        foreach (var (start, end) in windows)
        {
            AddPages(pages, start, end);
        }

        var mapped = new HashSet<uint>();
        await ProbeAsync(pages.ToArray(), mapped).ConfigureAwait(false);
        for (ulong page = _plan.CodeStart; page < codeEnd; page += PinePlanValidator.PageSize)
        {
            if (!mapped.Contains((uint)page))
            {
                throw new PineProtocolException($"Code page 0x{page:X8} is not readable; the segment table does not match the guest.");
            }
        }

        var code = await ReadWordsAsync(_plan.CodeStart, _plan.CodeSize, null).ConfigureAwait(false);
        await CrossCheckByteOrderAsync(code).ConfigureAwait(false);
        var finds = new List<PineFindEvidence>();
        for (var index = 0; index < _plan.Finds.Count; index++)
        {
            finds.Add(await ScanAsync(_plan.Finds[index], windows[index], mapped, code).ConfigureAwait(false));
        }

        var after = await IdentityAsync().ConfigureAwait(false);
        var model = Replay(code);
        _session.ThrowIfCancellationRequested();
        for (var index = 0; index < finds.Count; index++)
        {
            finds[index] = finds[index] with { ModelWrites = model.Writes[index], ChunkOutcomeInvariant = model.Invariant[index] };
        }

        // Immediately before the evidence leaves the session: a cancellation
        // that arrived at any point wins over a complete-looking result.
        _session.ThrowIfCancellationRequested();
        return new PineEvidence(
            before,
            after,
            _version!,
            Ranges(mapped),
            Convert.ToHexString(SHA256.HashData(code)),
            Convert.ToHexString(SHA256.HashData(model.After)),
            finds,
            _batches,
            _identityChecks);
    }

    // Identity binding: ID, UUID, GameVersion, Title and Version in one batch,
    // then Status alone. Every check must equal the plan and the first check.
    private async Task<PineIdentity> IdentityAsync()
    {
        var values = await ExchangeAsync(
            [new(PineCommand.Id), new(PineCommand.Uuid), new(PineCommand.GameVersion), new(PineCommand.Title), new(PineCommand.Version)])
            .ConfigureAwait(false);
        var status = (PineEmuStatus)(await ExchangeAsync([new(PineCommand.Status)]).ConfigureAwait(false))[0].Number;
        _identityChecks++;
        _sinceIdentity = 0;
        _alwaysPaused &= status == PineEmuStatus.Paused;
        var identity = new PineIdentity(values[0].Text!, values[2].Text!, values[1].Text!, values[3].Text!, status);
        if (!string.Equals(identity.Serial, _plan.Serial, StringComparison.Ordinal) ||
            !string.Equals(identity.AppVersion, _plan.AppVersion, StringComparison.Ordinal) ||
            !string.Equals(identity.PpuHash, _plan.PpuHash, StringComparison.Ordinal))
        {
            throw new PineIdentityException("The running game is not the game, version and executable of the plan.");
        }

        if (status == PineEmuStatus.Shutdown)
        {
            throw new PineIdentityException("The game stopped during the PINE session.");
        }

        if ((_first is not null && !string.Equals(_first.Title, identity.Title, StringComparison.Ordinal)) ||
            (_version is not null && !string.Equals(_version, values[4].Text, StringComparison.Ordinal)))
        {
            throw new PineIdentityException("The game title or RPCS3 version changed during the PINE session.");
        }

        _first ??= identity;
        _version ??= values[4].Text;
        return identity;
    }

    private async Task<IReadOnlyList<PineValue>> DataAsync(IReadOnlyList<PineRequest> requests)
    {
        var values = await ExchangeAsync(requests).ConfigureAwait(false);
        if (++_sinceIdentity >= _limits.BatchesPerIdentityCheck)
        {
            await IdentityAsync().ConfigureAwait(false);
        }

        return values;
    }

    private async Task<IReadOnlyList<PineValue>> ExchangeAsync(IReadOnlyList<PineRequest> requests)
    {
        if (++_batches > _limits.MaxBatches)
        {
            throw new PineLimitException($"The session needs more than {_limits.MaxBatches} PINE batches.");
        }

        var request = PineProtocol.BuildRequest(requests);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_session);
        deadline.CancelAfter(_limits.BatchDeadline);
        try
        {
            await _stream.WriteAsync(request, deadline.Token).ConfigureAwait(false);
            var header = new byte[4];
            await ReadExactAsync(header, deadline.Token).ConfigureAwait(false);
            var declared = BinaryPrimitives.ReadUInt32LittleEndian(header);
            PineProtocol.CheckDeclaredSize(declared, requests);
            var reply = new byte[declared];
            header.CopyTo(reply, 0);
            await ReadExactAsync(reply.AsMemory(4), deadline.Token).ConfigureAwait(false);
            if (_stream.DataAvailable)
            {
                throw new PineProtocolException("The PINE server sent bytes beyond its declared reply.");
            }

            return PineProtocol.ParseReply(reply, requests);
        }
        catch (OperationCanceledException) when (!_session.IsCancellationRequested)
        {
            throw new PineProtocolException("A PINE batch did not complete within its deadline.");
        }
        catch (IOException ex)
        {
            // A cancelled socket can also end as an IO failure; the
            // cancellation is the cause and is reported as such.
            _session.ThrowIfCancellationRequested();
            throw new PineProtocolException("The PINE connection failed: " + ex.Message);
        }
    }

    private async Task ReadExactAsync(Memory<byte> buffer, CancellationToken token)
    {
        var read = 0;
        while (read < buffer.Length)
        {
            var count = await _stream.ReadAsync(buffer[read..], token).ConfigureAwait(false);
            if (count == 0)
            {
                throw new PineProtocolException("The PINE server closed the connection inside a reply.");
            }

            read += count;
        }
    }

    // One bad address fails a whole batch, so a failed probe batch is split
    // until each failing page stands alone.
    private async Task ProbeAsync(uint[] pages, HashSet<uint> mapped)
    {
        for (var offset = 0; offset < pages.Length; offset += _limits.MaxProbesPerBatch)
        {
            await ProbeGroupAsync(pages.AsMemory(offset, Math.Min(_limits.MaxProbesPerBatch, pages.Length - offset)), mapped).ConfigureAwait(false);
        }
    }

    private async Task ProbeGroupAsync(ReadOnlyMemory<uint> pages, HashSet<uint> mapped)
    {
        try
        {
            var requests = pages.ToArray().Select(page => new PineRequest(PineCommand.Read8, page)).ToArray();
            await DataAsync(requests).ConfigureAwait(false);
            mapped.UnionWith(pages.ToArray());
        }
        catch (PineProtocolException ex) when (ex.BatchFailed)
        {
            if (pages.Length == 1)
            {
                return;
            }

            var half = pages.Length / 2;
            await ProbeGroupAsync(pages[..half], mapped).ConfigureAwait(false);
            await ProbeGroupAsync(pages[half..], mapped).ConfigureAwait(false);
        }
    }

    // Read8 x 8 must equal the big-endian bytes of Read64 at the same address
    // and the code image. A palindromic word (for example all zero) cannot
    // show a byte-order error, so the first non-palindromic code word is used;
    // a code segment without one cannot be confirmed.
    private async Task CrossCheckByteOrderAsync(byte[] code)
    {
        var offset = -1;
        for (var candidate = 0; candidate + Read64PerWord <= code.Length; candidate += Read64PerWord)
        {
            if (!IsPalindrome(code, candidate))
            {
                offset = candidate;
                break;
            }
        }

        if (offset < 0)
        {
            throw new PineProtocolException("The code segment has no word that can confirm the byte order; no evidence is kept.");
        }

        var address = _plan.CodeStart + (uint)offset;
        var requests = Enumerable.Range(0, Read64PerWord).Select(index => new PineRequest(PineCommand.Read8, address + (uint)index))
            .Append(new PineRequest(PineCommand.Read64, address))
            .ToArray();
        var values = await DataAsync(requests).ConfigureAwait(false);
        var word = new byte[Read64PerWord];
        PineProtocol.WriteGuestBytes(values[Read64PerWord].Number, word);
        for (var index = 0; index < Read64PerWord; index++)
        {
            if (word[index] != (byte)values[index].Number || word[index] != code[offset + index])
            {
                throw new PineProtocolException("Read64 and Read8 disagree on byte order; no evidence is kept.");
            }
        }
    }

    private static bool IsPalindrome(byte[] bytes, int offset)
    {
        for (var index = 0; index < Read64PerWord / 2; index++)
        {
            if (bytes[offset + index] != bytes[offset + Read64PerWord - 1 - index])
            {
                return false;
            }
        }

        return true;
    }

    // Reads [start, start + size) as Read64 words; words inside the code
    // segment are taken from codeImage when it is supplied.
    private async Task<byte[]> ReadWordsAsync(uint start, uint size, byte[]? codeImage)
    {
        var buffer = new byte[size];
        var pending = new List<(int Offset, PineRequest Request)>();
        for (long offset = 0; offset < size; offset += Read64PerWord)
        {
            var address = start + (uint)offset;
            if (codeImage is not null && address >= _plan.CodeStart && (ulong)address + Read64PerWord <= (ulong)_plan.CodeStart + _plan.CodeSize)
            {
                codeImage.AsSpan((int)(address - _plan.CodeStart), Read64PerWord).CopyTo(buffer.AsSpan((int)offset));
                continue;
            }

            pending.Add(((int)offset, new PineRequest(PineCommand.Read64, address)));
            if (pending.Count == _limits.MaxReadsPerBatch)
            {
                await FlushAsync(pending, buffer).ConfigureAwait(false);
            }
        }

        await FlushAsync(pending, buffer).ConfigureAwait(false);
        return buffer;
    }

    private async Task FlushAsync(List<(int Offset, PineRequest Request)> pending, byte[] buffer)
    {
        if (pending.Count == 0)
        {
            return;
        }

        var values = await DataAsync(pending.Select(item => item.Request).ToArray()).ConfigureAwait(false);
        for (var index = 0; index < values.Count; index++)
        {
            PineProtocol.WriteGuestBytes(values[index].Number, buffer.AsSpan(pending[index].Offset, Read64PerWord));
        }

        pending.Clear();
    }

    // Counts every occurrence that starts in [low, high): a superset of the
    // PRX matches, so "none outside code" is never over-claimed.
    private async Task<PineFindEvidence> ScanAsync(PineFindPlan find, (ulong Start, ulong End) window, HashSet<uint> mapped, byte[] code)
    {
        var pattern = Convert.FromHexString(find.Original);
        ulong high = Math.Max(find.Start, find.Stop);
        var inCode = new List<uint>();
        var outside = 0;
        var unread = new List<PineRange>();
        foreach (var run in Runs(window, mapped, unread))
        {
            var alignedStart = run.Start & ~7UL;
            var alignedEnd = (run.End + 7) & ~7UL;
            var bytes = await ReadWordsAsync((uint)alignedStart, (uint)(alignedEnd - alignedStart), code).ConfigureAwait(false);
            outside += Match(bytes, (int)(run.Start - alignedStart), (int)(run.End - run.Start), run.Start, high, pattern, inCode);
        }

        return new PineFindEvidence(find.Line, inCode, outside, unread, []);
    }

    // Returns the occurrences outside the code segment; adds those inside it.
    private int Match(byte[] bytes, int offset, int length, ulong start, ulong high, byte[] pattern, List<uint> inCode)
    {
        var span = bytes.AsSpan(offset, length);
        var outside = 0;
        for (var index = 0; index + pattern.Length <= span.Length; index++)
        {
            if ((index & 0xFFF) == 0)
            {
                _session.ThrowIfCancellationRequested();
            }

            var address = start + (ulong)index;
            if (address >= high || !span.Slice(index, pattern.Length).SequenceEqual(pattern))
            {
                continue;
            }

            if (address >= _plan.CodeStart && address + (ulong)pattern.Length <= (ulong)_plan.CodeStart + _plan.CodeSize)
            {
                if (++_matchesInCode > _limits.MaxMatchesAcrossFinds)
                {
                    throw new PineLimitException("The session exceeded the code match evidence limit.");
                }

                inCode.Add((uint)address);
            }
            else
            {
                outside++;
            }
        }

        return outside;
    }

    // Replays the PRX model on a code-only image. Everything outside the code
    // segment is unread, so a chunk reaching it may be read or skipped at
    // activation: ChunkOutcomeInvariant says both give the same trace.
    private (byte[] After, IReadOnlyList<PineWriteEvidence>[] Writes, bool[] Invariant) Replay(byte[] code)
    {
        var image = NclGuestImage.Create([new NclGuestRegion(_plan.CodeStart, code, NclGuestRegionClass.ImmutableCode)]);
        var after = (byte[])code.Clone();
        var writes = new IReadOnlyList<PineWriteEvidence>[_plan.Finds.Count];
        var invariant = new bool[_plan.Finds.Count];
        // One match budget for the whole replay, the same bound the scan
        // applies to code matches. Chained modeled writes can create matches
        // the scan of the unmodified code never counted; they spend it too.
        var remaining = _limits.MaxMatchesAcrossFinds;
        for (var index = 0; index < _plan.Finds.Count; index++)
        {
            _session.ThrowIfCancellationRequested();
            var find = _plan.Finds[index];
            var definition = new NclFindReplaceDefinition(
                find.Start, find.Stop, find.CountLimit, Convert.FromHexString(find.Original), Convert.FromHexString(find.Replacement));
            var skip = NclFindReplaceReference.Run(definition, image.Clone(), NclChunkReadPolicy.SkipUncertain, remaining, _session);
            var read = NclFindReplaceReference.Run(definition, image.Clone(), NclChunkReadPolicy.ReadUncertain, remaining, _session);
            var trace = NclFindReplaceReference.Run(definition, image, NclChunkReadPolicy.Faithful, remaining, _session);
            if (skip.BudgetExceeded || read.BudgetExceeded || trace.BudgetExceeded)
            {
                throw new PineLimitException("The model replay exceeded the code match evidence limit; no evidence is kept.");
            }

            remaining -= trace.Matches.Count;
            invariant[index] = SameEffect(trace, skip) && SameEffect(trace, read);
            foreach (var write in trace.Writes.Where(write => write.Applied))
            {
                write.Bytes.ToArray().CopyTo(after, (int)(write.Address - _plan.CodeStart));
            }

            writes[index] = trace.Writes.Select(write => new PineWriteEvidence(write.Address, write.Applied)).ToArray();
        }

        return (after, writes, invariant);
    }

    private static bool SameEffect(NclFindReplaceTrace left, NclFindReplaceTrace right) =>
        left.Matches.SequenceEqual(right.Matches) &&
        left.Writes.Count == right.Writes.Count &&
        left.Writes.Zip(right.Writes).All(pair =>
            pair.First.Address == pair.Second.Address &&
            pair.First.Applied == pair.Second.Applied &&
            pair.First.Bytes.SequenceEqual(pair.Second.Bytes));

    private static void AddPages(SortedSet<uint> pages, ulong start, ulong end)
    {
        if (start == end)
        {
            return;
        }

        for (var page = start & ~(ulong)(PinePlanValidator.PageSize - 1); page < end; page += PinePlanValidator.PageSize)
        {
            pages.Add((uint)page);
        }
    }

    private static IEnumerable<(ulong Start, ulong End)> Runs((ulong Start, ulong End) window, HashSet<uint> mapped, List<PineRange> unread)
    {
        var cursor = window.Start;
        while (cursor < window.End)
        {
            var page = cursor & ~(ulong)(PinePlanValidator.PageSize - 1);
            var isMapped = mapped.Contains((uint)page);
            var end = cursor;
            while (end < window.End && mapped.Contains((uint)(end & ~(ulong)(PinePlanValidator.PageSize - 1))) == isMapped)
            {
                end = Math.Min(window.End, (end & ~(ulong)(PinePlanValidator.PageSize - 1)) + PinePlanValidator.PageSize);
            }

            if (isMapped)
            {
                yield return (cursor, end);
            }
            else
            {
                unread.Add(new PineRange((uint)cursor, end));
            }

            cursor = end;
        }
    }

    private static List<PineRange> Ranges(HashSet<uint> mapped)
    {
        var ranges = new List<PineRange>();
        foreach (var page in mapped.Order())
        {
            var end = (ulong)page + PinePlanValidator.PageSize;
            if (ranges.Count > 0 && ranges[^1].End == page)
            {
                ranges[^1] = ranges[^1] with { End = end };
            }
            else
            {
                ranges.Add(new PineRange(page, end));
            }
        }

        return ranges;
    }
}
