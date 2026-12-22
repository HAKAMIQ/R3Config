using System.Security.Cryptography;
using R3Config.Svc.Discovery;

namespace R3Config.PineHelper;

// One read-only snapshot of caller-named guest ranges, over the same session,
// identity checks, probes and batches as the evidence collection.
public sealed partial class PineSession
{
    private const int ByteOrderAttempts = 8;

    public static Task<GuestSnapshotData> SnapshotAsync(GuestSnapshotPlan plan, PineLimits limits, CancellationToken cancel)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(limits);
        GuestSnapshotRules.Validate(plan.Request);
        var game = plan.Request.Game;
        var identity = new PinePlan(plan.Port, game.Serial, game.AppVersion, "PPU-" + game.PpuHash, 0, 0, []);
        return ConnectAsync(identity, limits, session => session.SnapshotCoreAsync(plan), cancel);
    }

    private async Task<GuestSnapshotData> SnapshotCoreAsync(GuestSnapshotPlan plan)
    {
        var first = await IdentityAsync().ConfigureAwait(false);

        // Before any memory read: a synthetic plan never reads a real server,
        // and a field plan never records a test server.
        if (GuestSnapshotRules.IsSyntheticServer(_version) != plan.Synthetic)
        {
            throw new PineIdentityException("The PINE server is not of the provenance the plan declares.");
        }

        var request = plan.Request;
        var pages = new SortedSet<uint>();
        foreach (var range in request.Ranges)
        {
            AddPages(pages, range.Start, range.End);
        }

        var mapped = new HashSet<uint>();
        await ProbeAsync(pages.ToArray(), mapped).ConfigureAwait(false);
        var readable = new List<GuestSnapshotRegion>();
        var unread = new List<PineRange>();
        foreach (var range in request.Ranges)
        {
            foreach (var run in Runs((range.Start, range.End), mapped, unread))
            {
                var alignedStart = run.Start & ~7UL;
                var alignedEnd = (run.End + 7) & ~7UL;
                var bytes = await ReadWordsAsync((uint)alignedStart, (uint)(alignedEnd - alignedStart), null).ConfigureAwait(false);
                readable.Add(new GuestSnapshotRegion(
                    (uint)run.Start, bytes.AsMemory((int)(run.Start - alignedStart), (int)(run.End - run.Start))));
            }
        }

        string? code = null;
        if (request.Code is { } segment)
        {
            var bytes = await ReadWordsAsync(segment.Start, segment.Length, null).ConfigureAwait(false);
            code = Convert.ToHexString(SHA256.HashData(bytes));
        }

        await ConfirmByteOrderAsync(readable).ConfigureAwait(false);
        await IdentityAsync().ConfigureAwait(false);
        _session.ThrowIfCancellationRequested();
        return new GuestSnapshotData(
            request.Game,
            first.Title,
            _version!,
            _alwaysPaused,
            readable,
            unread.Select(range => new GuestScanRange(range.Start, (uint)(range.End - range.Start))).ToArray(),
            code,
            _batches,
            _identityChecks);
    }

    // Read64 and Read8 of one address in one batch must agree. Live values may
    // change between the two reads, so a disagreement is only an error when no
    // other word agrees; a word that reads the same in both orders proves
    // nothing and needs no proof, because its bytes are right either way.
    private async Task ConfirmByteOrderAsync(List<GuestSnapshotRegion> regions)
    {
        var tried = 0;
        foreach (var address in OrderedWords(regions))
        {
            if (tried++ == ByteOrderAttempts)
            {
                break;
            }

            var requests = Enumerable.Range(0, Read64PerWord)
                .Select(index => new PineRequest(PineCommand.Read8, address + (uint)index))
                .Append(new PineRequest(PineCommand.Read64, address))
                .ToArray();
            var values = await DataAsync(requests).ConfigureAwait(false);
            var word = new byte[Read64PerWord];
            PineProtocol.WriteGuestBytes(values[Read64PerWord].Number, word);
            var bytes = values.Take(Read64PerWord).Select(value => (byte)value.Number).ToArray();
            if (!IsPalindrome(word, 0) && word.AsSpan().SequenceEqual(bytes))
            {
                return;
            }
        }

        if (tried > 0)
        {
            throw new PineProtocolException("Read64 and Read8 disagree on byte order; no snapshot is kept.");
        }
    }

    // Aligned words inside the regions whose byte order is visible.
    private static IEnumerable<uint> OrderedWords(List<GuestSnapshotRegion> regions)
    {
        foreach (var region in regions)
        {
            var bytes = region.Bytes.ToArray();
            for (var offset = (int)((8 - (region.Start & 7)) & 7); offset + Read64PerWord <= bytes.Length; offset += Read64PerWord)
            {
                if (!IsPalindrome(bytes, offset))
                {
                    yield return region.Start + (uint)offset;
                }
            }
        }
    }
}

// The in-process form of the helper for callers that already run beside it.
public sealed class PineSnapshotReader(int port, PineLimits limits) : IGuestSnapshotReader
{
    public async Task<GuestSnapshotData> ReadAsync(GuestSnapshotRequest request, bool synthetic, CancellationToken cancellationToken)
    {
        try
        {
            return await PineSession.SnapshotAsync(new GuestSnapshotPlan(port, request, synthetic), limits, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (PineIdentityException ex)
        {
            throw new GuestSnapshotException(GuestSnapshotError.IdentityMismatch, ex.Message, ex);
        }
        catch (PineProtocolException ex)
        {
            throw new GuestSnapshotException(GuestSnapshotError.ProtocolFailed, ex.Message, ex);
        }
        catch (PineLimitException ex)
        {
            throw new GuestSnapshotException(GuestSnapshotError.LimitExceeded, ex.Message, ex);
        }
        catch (PineUnavailableException ex)
        {
            throw new GuestSnapshotException(GuestSnapshotError.Unavailable, ex.Message, ex);
        }
    }
}
