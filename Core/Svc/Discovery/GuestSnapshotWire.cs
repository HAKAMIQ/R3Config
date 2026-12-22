using System.Text;
using System.Text.Json;

namespace R3Config.Svc.Discovery;

public sealed record GuestSnapshotPlan(int Port, GuestSnapshotRequest Request, bool Synthetic);

// One snapshot between the PINE helper process and its parent: a plan line on
// stdin; on stdout one JSON header line and then the raw readable bytes. The
// memory crosses a pipe only and is never written to a file.
public static class GuestSnapshotWire
{
    public const int MaxHeaderBytes = 1024 * 1024;
    private const string Format = "R3-GUEST-SNAPSHOT-1";

    public static string WritePlan(GuestSnapshotPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        return JsonSerializer.Serialize(new PlanText(
            Format,
            plan.Port,
            plan.Synthetic,
            plan.Request.Game,
            plan.Request.Ranges.Select(Range).ToArray(),
            plan.Request.Code is { } code ? Range(code) : null));
    }

    // Null when the line is not a valid plan of this format.
    public static GuestSnapshotPlan? ReadPlan(string? line)
    {
        if (line is null)
        {
            return null;
        }

        try
        {
            if (JsonSerializer.Deserialize<PlanText>(line) is not { } plan || plan.Format != Format ||
                plan.Port is <= 0 or > 65535 || plan.Game is null || plan.Ranges is null || plan.Ranges.Contains(null!))
            {
                return null;
            }

            var request = new GuestSnapshotRequest(
                plan.Game, plan.Ranges.Select(Range).ToArray(), plan.Code is { } code ? Range(code) : null);
            GuestSnapshotRules.Validate(request);
            return new GuestSnapshotPlan(plan.Port, request, plan.Synthetic);
        }
        catch (Exception ex) when (ex is JsonException or GuestSnapshotException)
        {
            return null;
        }
    }

    public static async Task WriteAsync(Stream output, GuestSnapshotData data, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(data);
        var header = JsonSerializer.Serialize(new HeaderText(
            Format,
            data.Game,
            data.Title,
            data.ServerVersion,
            data.Paused,
            data.Readable.Select(region => new RangeText(region.Start, (uint)region.Bytes.Length)).ToArray(),
            data.Unreadable.Select(Range).ToArray(),
            data.CodeSha256,
            data.Batches,
            data.IdentityChecks,
            GuestSnapshotRules.Digest(data)));
        await output.WriteAsync(Encoding.UTF8.GetBytes(header + "\n"), cancellationToken).ConfigureAwait(false);
        foreach (var region in data.Readable)
        {
            await output.WriteAsync(region.Bytes, cancellationToken).ConfigureAwait(false);
        }

        await output.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    public static Task<GuestSnapshotData> ReadAsync(Stream input, CancellationToken cancellationToken) =>
        ReadAsync(input, new GuestBatchMemory(), cancellationToken);

    internal static async Task<GuestSnapshotData> ReadAsync(
        Stream input, GuestBatchMemory memory, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        GuestBatchMemory.Lease? lease = null;
        var given = false;
        using var buffered = new BufferedStream(input, 64 * 1024);
        try
        {
            var line = await HeaderAsync(buffered, cancellationToken).ConfigureAwait(false);
            if (JsonSerializer.Deserialize<HeaderText>(line) is not { } header || header.Format != Format ||
                header.Game is null || header.Title is null || header.ServerVersion is null ||
                header.Readable is null || header.Unreadable is null ||
                header.Readable.Contains(null!) || header.Unreadable.Contains(null!))
            {
                throw Broken("The helper sent no valid snapshot header.");
            }

            // Bounded before anything is allocated.
            var total = header.Readable.Sum(range => (long)range.Length);
            if (total > GuestSnapshotRules.MaxBytes)
            {
                throw new GuestSnapshotException(
                    GuestSnapshotError.LimitExceeded, "The helper announced more memory than a snapshot may hold.");
            }

            lease = memory.Rent((int)total);
            var left = lease.Memory;
            await buffered.ReadExactlyAsync(left, cancellationToken).ConfigureAwait(false);
            var regions = new List<GuestSnapshotRegion>();
            foreach (var range in header.Readable)
            {
                regions.Add(new GuestSnapshotRegion(range.Start, left[..(int)range.Length]));
                left = left[(int)range.Length..];
            }

            if (await buffered.ReadAsync(new byte[1], cancellationToken).ConfigureAwait(false) != 0)
            {
                throw Broken("The helper sent bytes beyond its snapshot.");
            }

            var data = new GuestSnapshotData(
                header.Game,
                header.Title,
                header.ServerVersion,
                header.Paused,
                regions,
                header.Unreadable.Select(Range).ToArray(),
                header.CodeSha256,
                header.Batches,
                header.IdentityChecks)
            {
                Memory = lease
            };
            given = string.Equals(GuestSnapshotRules.Digest(data), header.Digest, StringComparison.Ordinal);
            return given ? data : throw Broken("The snapshot bytes do not match their digest.");
        }
        catch (Exception ex) when (ex is JsonException or EndOfStreamException)
        {
            throw Broken("The snapshot was cut short or is not readable.", ex);
        }
        finally
        {
            if (!given)
            {
                lease?.Dispose();
            }
        }
    }

    private static async Task<byte[]> HeaderAsync(Stream input, CancellationToken cancellationToken)
    {
        using var line = new MemoryStream();
        var next = new byte[1];
        while (line.Length <= MaxHeaderBytes &&
               await input.ReadAsync(next, cancellationToken).ConfigureAwait(false) == 1)
        {
            if (next[0] == (byte)'\n')
            {
                return line.ToArray();
            }

            line.WriteByte(next[0]);
        }

        throw Broken("The helper sent no complete snapshot header.");
    }

    private static GuestSnapshotException Broken(string message, Exception? inner = null) =>
        new(GuestSnapshotError.ProtocolFailed, message, inner);

    private static RangeText Range(GuestScanRange range) => new(range.Start, range.Length);

    private static GuestScanRange Range(RangeText range) => new(range.Start, range.Length);

    private sealed record RangeText(uint Start, uint Length);

    private sealed record PlanText(
        string Format,
        int Port,
        bool Synthetic,
        GuestGameKey Game,
        RangeText[] Ranges,
        RangeText? Code);

    private sealed record HeaderText(
        string Format,
        GuestGameKey Game,
        string Title,
        string ServerVersion,
        bool Paused,
        RangeText[] Readable,
        RangeText[] Unreadable,
        string? CodeSha256,
        int Batches,
        int IdentityChecks,
        string Digest);
}
