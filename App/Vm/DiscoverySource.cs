using System.Buffers.Binary;
using System.Security.Cryptography;
using R3Config.Svc.Discovery;

namespace R3Config.Vm;

// Where the discovery window gets its snapshots. Session is null until the
// user agreed to read the running game; nothing can be scanned then.
// Without a map, the ranges of the session's own request are all there is.
internal sealed record DiscoverySource(
    GuestSnapshotSession? Session,
    GuestScanRange PointerModule,
    string TitleKey,
    string NoteKey,
    IGuestMemoryMapSource? Map = null)
{
    public GuestSweep? Sweep { get; } =
        Session is null ? null : new GuestSweep(Session, Map ?? new GuestFixedMemoryMap(Session.Request.Ranges));

    // The executable's own global data, its code segments, and the patches
    // RPCS3 applied to that code in this boot. No code: no code analysis.
    public IReadOnlyList<GuestScanRange> StaticData { get; init; } = [];

    public IReadOnlyList<GuestScanRange> Code { get; init; } = [];

    public int PatchesApplied { get; init; }
}

// The offline practice game: plain memory that changes between snapshots the
// way a played game would. Every second snapshot follows an action, the others
// follow a pause. The scan results are computed from it, never stored in it.
internal sealed class DiscoveryFixture : IGuestSnapshotReader, IGuestBootProbe
{
    private const uint Heap = 0x3000_0000;
    private const uint Module = 0x0002_0000;
    private const uint Code = 0x0001_0000;
    private const int CodeSize = 0x100;
    private const int Size = 0x2000;
    private static readonly GuestGameKey Game = new("TEST00000", "01.00", new string('7', 40));
    private static readonly GuestBootIdentity Boot =
        new(null, DateTime.UnixEpoch, 0, new string('0', 64));

    private int _reads;
    private GuestBootIdentity _boot = Boot;

    // code: the practice game also has the code that lowers its counter, for
    // the analysis from address to instruction.
    public static DiscoverySource Create(bool code = false) => Create(code, out _);

    public static DiscoverySource Create(bool code, out DiscoveryFixture fixture)
    {
        fixture = new DiscoveryFixture();
        var module = new GuestScanRange(Module, 0x100);
        var request = new GuestSnapshotRequest(Game, [module, new GuestScanRange(Heap, Size)]);
        return new DiscoverySource(
            new GuestSnapshotSession(fixture, fixture, request, CheatProvenance.SyntheticFixture),
            module,
            "Fixture",
            "Offline")
        {
            StaticData = [module],
            Code = code ? [new GuestScanRange(Code, CodeSize)] : []
        };
    }

    // More pointers near the counter, each at another distance, for the tests.
    public int OtherPlaces { get; set; }

    // How often the code was read, for the tests.
    public int CodeReads { get; private set; }

    // The game starts again: a new boot whose memory starts over.
    public void Reboot()
    {
        _boot = _boot with { BootOffset = _boot.BootOffset + 1 };
        _reads = 0;
    }

    public Task<GuestBootObservation?> ObserveAsync(CancellationToken cancellationToken) =>
        Task.FromResult<GuestBootObservation?>(new GuestBootObservation(Game, _boot));

    public Task<GuestSnapshotData> ReadAsync(GuestSnapshotRequest request, bool synthetic, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        CodeReads += request.Code is null ? 0 : 1;
        var actions = (_reads++ + 1) / 2 % 20;
        var heap = new byte[Size];
        var module = new byte[0x100];
        var code = new byte[CodeSize];

        // lwz r3,0x10(r9); addi r3,r3,-1; stw r3,0x10(r9); blr: the counter at object + 0x10.
        BinaryPrimitives.WriteUInt32BigEndian(code.AsSpan(0), 0x80690010);
        BinaryPrimitives.WriteUInt32BigEndian(code.AsSpan(4), 0x3863FFFF);
        BinaryPrimitives.WriteUInt32BigEndian(code.AsSpan(8), 0x90690010);
        BinaryPrimitives.WriteUInt32BigEndian(code.AsSpan(12), 0x4E800020);

        // Module pointer -> object that holds the 32-bit counter.
        BinaryPrimitives.WriteUInt32BigEndian(module.AsSpan(0x40), Heap + 0x400);
        for (var place = 1; place <= OtherPlaces; place++)
        {
            BinaryPrimitives.WriteUInt32BigEndian(module.AsSpan(0x40 + (place * 4)), Heap + 0x400 - ((uint)place * 0x10));
        }

        // One falling counter per value type, with an equal value that never moves.
        heap[0x100] = (byte)(30 - actions);
        heap[0x101] = 30;
        BinaryPrimitives.WriteUInt16BigEndian(heap.AsSpan(0x200), (ushort)(300 - actions));
        BinaryPrimitives.WriteUInt16BigEndian(heap.AsSpan(0x202), 300);
        BinaryPrimitives.WriteUInt32BigEndian(heap.AsSpan(0x410), (uint)(30 - actions));
        BinaryPrimitives.WriteUInt32BigEndian(heap.AsSpan(0x420), 30);
        BinaryPrimitives.WriteUInt64BigEndian(heap.AsSpan(0x600), (ulong)(60 - actions));
        BinaryPrimitives.WriteUInt64BigEndian(heap.AsSpan(0x608), 60);
        BinaryPrimitives.WriteSingleBigEndian(heap.AsSpan(0x800), 100f - (2.5f * actions));
        BinaryPrimitives.WriteSingleBigEndian(heap.AsSpan(0x804), 100f);
        BinaryPrimitives.WriteDoubleBigEndian(heap.AsSpan(0xA00), 75d - actions);
        BinaryPrimitives.WriteDoubleBigEndian(heap.AsSpan(0xA08), 75d);

        // Money rises and is mirrored, so no scan can tell which copy counts.
        BinaryPrimitives.WriteUInt32BigEndian(heap.AsSpan(0xC00), (uint)(500 + (50 * actions)));
        BinaryPrimitives.WriteUInt32BigEndian(heap.AsSpan(0xC04), (uint)(500 + (50 * actions)));
        return Task.FromResult(new GuestSnapshotData(
            Game,
            "Offline practice game",
            "R3Config" + GuestSnapshotRules.SyntheticServerSuffix,
            true,
            [.. request.Ranges.Select(Read)],
            [],
            request.Code is { } segment ? Convert.ToHexString(SHA256.HashData(code.AsSpan((int)(segment.Start - Code), (int)segment.Length))) : null,
            0,
            0));

        GuestSnapshotRegion Read(GuestScanRange range)
        {
            var (start, bytes) = range.Start < Module ? (Code, code) : range.Start < Heap ? (Module, module) : (Heap, heap);
            return new GuestSnapshotRegion(range.Start, bytes.AsMemory((int)(range.Start - start), (int)range.Length));
        }
    }
}
