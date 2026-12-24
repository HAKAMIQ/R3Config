using System.Buffers.Binary;
using System.IO;
using R3Config.Mdl;
using R3Config.PineHelper;
using R3Config.Svc;
using R3Config.Svc.Discovery;

namespace R3Config.Tests;

// The synthetic game behind FakePineServer and discovery end to end on it.
internal static partial class SnapshotBridgeT
{
    // Four gameplay values found only by acting on the game and scanning
    // snapshots; the scanner is never told an address.
    private static async Task Scenarios(string root)
    {
        (string Name, MemoryScanFormat Format, MemoryScanFilter First, MemoryScanKind Change, Action<SyntheticGame> Act,
            Func<SyntheticGame, uint> Address, ValueDiscoveryConfidence Expected)[] cases =
        [
            ("ammunition", new(MemoryValueType.Unsigned32), new(MemoryScanKind.Exact, Word(30)), MemoryScanKind.Decreased,
                game => game.Shoot(), game => game.Ammo, ValueDiscoveryConfidence.Located),
            ("health", new(MemoryValueType.SinglePrecision), new(MemoryScanKind.Unknown), MemoryScanKind.Decreased,
                game => game.Hurt(), game => game.Health, ValueDiscoveryConfidence.Located),
            ("money", new(MemoryValueType.Signed32), new(MemoryScanKind.Unknown), MemoryScanKind.Increased,
                game => game.Earn(), game => game.Money, ValueDiscoveryConfidence.MultipleCorrelatedAddresses),
            ("energy", new(MemoryValueType.Unsigned16), new(MemoryScanKind.Unknown), MemoryScanKind.Changed,
                game => game.Run(), game => game.Energy, ValueDiscoveryConfidence.Located)
        ];
        foreach (var item in cases)
        {
            await using var rig = new Rig(root, "scenario-" + item.Name);
            var ranges = rig.Session.Request.Ranges;
            var snapshot = await rig.Session.AcquireAsync(null, CancellationToken.None);
            var trace = ValueDiscovery.Begin(
                snapshot.Session,
                MemoryScanner.First(snapshot.TryRead, ranges, item.Format, item.First, item.Format.Width),
                snapshot.Sequence);
            var start = trace.Result.Count;
            Assert(start > 1, "The first scan of " + item.Name + " must leave several candidates.");
            Assert(trace.Assessment.Confidence == ValueDiscoveryConfidence.Candidate, "A first scan proves nothing.");

            async Task Step(MemoryScanKind kind, DiscoveryObservation observation)
            {
                snapshot = await rig.Session.AcquireAsync(snapshot, CancellationToken.None);
                trace = trace.Refine(snapshot.Session, snapshot.Sequence, snapshot.TryRead, new MemoryScanFilter(kind), observation);
                Assert(trace.Result.Count > 0, item.Name + " was lost by " + kind);
            }

            rig.Game.Tick();
            item.Act(rig.Game);
            await Step(item.Change, DiscoveryObservation.ControlledChange);
            rig.Game.Tick();
            await Step(MemoryScanKind.Unchanged, DiscoveryObservation.UnchangedControl);
            rig.Game.Tick();
            item.Act(rig.Game);
            await Step(item.Change, DiscoveryObservation.ControlledChange);

            Assert(trace.Result.Count < start && trace.Assessment.Confidence == item.Expected,
                $"{item.Name}: {start} -> {trace.Result.Count} candidates, {trace.Assessment.Confidence}");
            Assert(Enumerable.Range(0, trace.Result.Count).Any(index => trace.Result.AddressAt(index) == item.Address(rig.Game)),
                "The real address of " + item.Name + " survives.");

            // A value that was found is a location, not a cheat.
            var preview = CheatExport.Preview(new CheatDraft(
                "Infinite " + item.Name, "Synthetic Title", CheatOperation.ValueCandidate, null, trace.Result.AddressAt(0), default));
            Assert(preview.Status == CheatEvidenceStatus.Located && preview.Ncl is null && preview.RpcS3Yaml is null,
                "Finding " + item.Name + " must not produce a cheat.");

            // A reboot ends the trace.
            rig.Game.AppendBoot(rig.LogPath, "0:09:00.000000");
            await ErrorAsync(GuestSnapshotError.SessionChanged, () => rig.Session.AcquireAsync(snapshot, CancellationToken.None),
                "A trace across a reboot");
        }

        Console.WriteLine("D PASS: ammunition, health, money and energy found through the bridge; no located value became a cheat.");
    }

    private static async Task Authoring(string root)
    {
        // Two boots of one build. The second one allocates its objects
        // elsewhere; pointer, code and patch evidence must hold in both.
        await using var first = new Rig(root, "author-1", code: true);
        await using var second = new Rig(root, "author-2", code: true, heap: 0x3080_0000, time: "0:00:03.000000");
        var one = await first.Session.AcquireAsync(null, CancellationToken.None);
        var two = await second.Session.AcquireAsync(null, CancellationToken.None);
        Assert(one.Session != two.Session && one.CodeSha256 == two.CodeSha256, "Two boots of one executable.");

        var module = new GuestScanRange(SyntheticGame.ModuleStart, SyntheticGame.PageSize);
        var chains = PointerDiscovery.Find(
            one.TryRead, [module, new GuestScanRange(first.Game.Heap, SyntheticGame.PageSize)], module, first.Game.Ammo,
            GuestPointerWidth.Bits32, new PointerWindow(0, 0x40), 3).Chains;
        PointerBoot Boot(GuestSnapshot snapshot, SyntheticGame game) =>
            new(snapshot.CodeSha256!, snapshot.Session, snapshot.TryRead, module, game.Ammo);
        var confirmed = chains.Where(chain => PointerDiscovery.ConfirmsAcrossBoots(chain, Boot(one, first.Game), Boot(two, second.Game))).ToArray();
        Assert(chains.Count > confirmed.Length && confirmed.Length == 1 && confirmed[0].Offsets.SequenceEqual([0x20, 0x10]),
            $"One of {chains.Count} chains survives relocation, found {confirmed.Length}.");
        Assert(!PointerDiscovery.ConfirmsAcrossBoots(confirmed[0], Boot(one, first.Game), Boot(one, first.Game)), "One boot never confirms itself.");
        Assert(CheatExport.Preview(new CheatDraft("Ammo pointer", "Synthetic Title", CheatOperation.PointerChain, null, first.Game.Ammo, default)).Status ==
               CheatEvidenceStatus.RuntimeExecutionRequired, "A pointer chain needs a runtime and is never exported.");

        // The store that writes ammunition, read from guest code.
        var trace = PpuControlFlow.Trace(one.TryRead, new GuestScanRange(SyntheticGame.CodeStart, 0x20), SyntheticGame.CodeStart);
        var store = trace.Single(instruction => instruction.Kind == PpuInstructionKind.Store);
        var registers = new ulong[32];
        registers[9] = first.Game.Object;
        Assert(store.TryGuestAddress(registers, out var target) && target == first.Game.Ammo, "The store addresses the located value.");

        // Synthetic patch: the decrement is replaced in both boots.
        async Task<CheatObservation> Patched(Rig rig, GuestSnapshot before)
        {
            rig.Game.PatchDecrement();
            var after = await rig.Session.AcquireAsync(before, CancellationToken.None);
            Assert(CheatObservation.FromSnapshots(after, before, SyntheticGame.DecrementAddress, 4) is null, "Snapshots in the wrong order.");
            return CheatObservation.FromSnapshots(before, after, SyntheticGame.DecrementAddress, 4, new NclAddressDomain(
                rig.Game.Key.Serial + "-PPU-" + rig.Game.Key.PpuHash, SyntheticGame.CodeStart, SyntheticGame.PageSize, SyntheticGame.CodeStart))
                ?? throw new InvalidOperationException("No observation.");
        }

        var observedOne = await Patched(first, one);
        var observedTwo = await Patched(second, two);
        Assert(CheatObservation.FromSnapshots(one, two, SyntheticGame.DecrementAddress, 4) is null, "Snapshots of two boots are not one observation.");
        var draft = new CheatDraft(
            "Infinite ammunition", "Synthetic Title", CheatOperation.FixedAddressReplacement, observedOne.Game,
            SyntheticGame.DecrementAddress, observedOne.After, observedOne, observedTwo);
        var preview = CheatExport.Preview(draft);
        Assert(preview.Status == CheatEvidenceStatus.StaticPatchEligible && preview.Experimental &&
               preview.Evidence.Contains("not verified on a real game", StringComparison.Ordinal) &&
               preview.Evidence.Contains(observedOne.SnapshotId, StringComparison.Ordinal) && CheatExport.IsCurrent(preview, draft),
            "Two synthetic sessions make an experimental preview: " + preview.Status);
        var parsed = NclParser.ReadText(preview.Ncl!, dialect: NclDialect.ArtemisPs3);
        var write = NclStaticLowerer.Lower(parsed.Cheats.Single()).Writes.Single();
        Assert(write.Address == SyntheticGame.DecrementAddress && write.Bytes.SequenceEqual(new byte[] { 0x60, 0, 0, 0 }),
            "The NCL preview round-trips to the observed bytes.");
        var yaml = new YamlDotNet.RepresentationModel.YamlStream();
        yaml.Load(new StringReader(preview.RpcS3Yaml!));
        Assert(yaml.Documents.Count == 1 && preview.RpcS3Yaml!.Contains("PPU-" + first.Game.Key.PpuHash, StringComparison.Ordinal),
            "The YAML preview parses and names the executable.");

        // The same evidence labelled as a field session exports nothing.
        var field = CheatExport.Preview(draft with
        {
            Provenance = CheatProvenance.Field,
            First = observedOne with { Provenance = CheatProvenance.Field },
            Second = observedTwo with { Provenance = CheatProvenance.Field }
        });
        Assert(field.Ncl is null && field.RpcS3Yaml is null && field.Status == CheatEvidenceStatus.Located, "Field evidence stays unexported.");
        Assert(CheatExport.Preview(draft with { Second = observedOne }).RpcS3Yaml is null, "One session is not enough.");
        Console.WriteLine("D PASS: pointer relocation, PowerPC store analysis, two-session authoring and NCL/YAML previews through the bridge.");
    }

    // One session: a game, its server, its log and its process identity.
    private sealed class Rig : IAsyncDisposable
    {
        public Rig(
            string root,
            string name,
            bool pauseGame = false,
            bool code = false,
            uint heap = 0x3000_0000,
            string time = "0:00:01.000000",
            GuestScanRange? extra = null)
        {
            LogPath = Path.Combine(root, name + ".log");
            Game = new SyntheticGame(heap);
            Game.Attach(Server);
            Server.Status = pauseGame ? PineEmuStatus.Paused : PineEmuStatus.Running;
            Game.WriteBoot(LogPath, time);
            Process = (4242, DateTime.UtcNow.AddMinutes(-1));
            Probe = new GuestLogBootProbe(LogPath, Game.Key.Serial, Game.Key.AppVersion, () => Process);
            var ranges = new List<GuestScanRange>
            {
                new(SyntheticGame.ModuleStart, SyntheticGame.PageSize),
                new(heap, SyntheticGame.PageSize)
            };
            if (code)
            {
                ranges.Insert(0, new GuestScanRange(SyntheticGame.CodeStart, SyntheticGame.PageSize));
            }

            if (extra is { } more)
            {
                ranges.Add(more);
            }

            Session = new GuestSnapshotSession(
                new PineSnapshotReader(Server.Port, Fast),
                Probe,
                new GuestSnapshotRequest(Game.Key, ranges, new GuestScanRange(SyntheticGame.CodeStart, SyntheticGame.PageSize)),
                CheatProvenance.SyntheticFixture);
        }

        public FakePineServer Server { get; } = new();

        public SyntheticGame Game { get; }

        public string LogPath { get; }

        public (int? ProcessId, DateTime StartedUtc)? Process { get; set; }

        public GuestLogBootProbe Probe { get; }

        public GuestSnapshotSession Session { get; }

        public ValueTask DisposeAsync() => Server.DisposeAsync();
    }
}

// A small game state in guest memory. Its values change only through its own
// actions, as a player would cause them.
internal sealed class SyntheticGame
{
    public const uint PageSize = 0x1000;
    public const uint CodeStart = 0x0001_0000;
    public const uint DecrementAddress = CodeStart + 4;
    public const uint ModuleStart = 0x0002_0000;
    private readonly byte[] _code = new byte[PageSize];
    private readonly byte[] _module = new byte[PageSize];
    private readonly byte[] _heap = new byte[PageSize];

    public SyntheticGame(uint heap = 0x3000_0000)
    {
        Heap = heap;
        var root = heap + 0x100;

        // lwz r3,0x10(r9); addi r3,r3,-1; stw r3,0x10(r9); blr
        Put(_code, 0, 0x80690010);
        Put(_code, 4, 0x3863FFFF);
        Put(_code, 8, 0x90690010);
        Put(_code, 12, 0x4E800020);

        // Module -> player -> weapon, and a stale pointer to this boot's weapon.
        Put(_module, 0x40, root);
        Put(_module, 0x80, 0x3000_0400);
        Put(_heap, 0x120, heap + 0x400);
        Put(_heap, 0x410, 30);
        Put(_heap, 0x420, BitConverter.SingleToUInt32Bits(100f));
        Put(_heap, 0x430, 500);
        Put(_heap, 0x434, 500);
        BinaryPrimitives.WriteUInt16BigEndian(_heap.AsSpan(0x440), 80);

        // Decoys: the same numbers, never touched by an action.
        Put(_heap, 0x800, 30);
        Put(_heap, 0x804, 30);
        Put(_heap, 0x808, 500);
    }

    public GuestGameKey Key { get; } = new("BLUS30001", "01.00", new string('a', 40));

    public uint Heap { get; }

    public uint Object => Heap + 0x400;

    public uint Ammo => Object + 0x10;

    public uint Health => Object + 0x20;

    public uint Money => Object + 0x30;

    public uint Energy => Object + 0x40;

    public void Attach(FakePineServer server)
    {
        server.Serial = Key.Serial;
        server.AppVersion = Key.AppVersion;
        server.Uuid = "PPU-" + Key.PpuHash;
        server.Map(CodeStart, _code);
        server.Map(ModuleStart, _module);
        server.Map(Heap, _heap);
    }

    public void Shoot() => Put(_heap, 0x410, Get(0x410) - 1);

    public void Hurt() => Put(_heap, 0x420, BitConverter.SingleToUInt32Bits(BitConverter.UInt32BitsToSingle(Get(0x420)) - 12.5f));

    public void Earn()
    {
        Put(_heap, 0x430, Get(0x430) + 50);
        Put(_heap, 0x434, Get(0x434) + 50);
    }

    public void Run() =>
        BinaryPrimitives.WriteUInt16BigEndian(_heap.AsSpan(0x440), (ushort)(BinaryPrimitives.ReadUInt16BigEndian(_heap.AsSpan(0x440)) - 3));

    // What the game does by itself: a frame counter and a countdown.
    public void Tick()
    {
        Put(_heap, 0xC00, Get(0xC00) + 7);
        Put(_heap, 0xC10, 0x0100_0000 - Get(0xC00));
    }

    public void PatchDecrement() => Put(_code, 4, 0x6000_0000);

    public uint AmmoValue => Get(0x410);

    public void WriteCode(uint address, uint word) => Put(_code, (int)(address - CodeStart), word);

    // More pointers from the module to the player object.
    public void AddRoots(int count)
    {
        for (var at = 0; at < count; at++)
        {
            Put(_module, 0x200 + (at * 4), Heap + 0x100);
        }
    }

    // Shooting through the game's own code: lwz r3,0x10(r9); addi r3,r3,-1;
    // stw r3,0x10(r9). A patched word changes what happens.
    public void ShootByCode()
    {
        var value = Get(0x410);
        var next = BinaryPrimitives.ReadUInt32BigEndian(_code.AsSpan(4)) == 0x3863FFFF ? value - 1 : value;
        if (BinaryPrimitives.ReadUInt32BigEndian(_code.AsSpan(8)) == 0x90690010)
        {
            Put(_heap, 0x410, next);
        }
    }

    public void WriteBoot(string path, string time, string? version = null, string? hash = null) =>
        File.WriteAllText(path, "0:00:00.000000 RPCS3 v0.0.0-fake synthetic log\n" + Boot(time, version, hash));

    public void AppendBoot(string path, string time) => File.AppendAllText(path, Boot(time, null, null));

    private string Boot(string time, string? version, string? hash) =>
        time + " SYS: Title: Synthetic Title\n" +
        time + " SYS: Serial: " + Key.Serial + "\n" +
        time + " SYS: Version: APP_VER=" + (version ?? Key.AppVersion) + " VERSION=" + (version ?? Key.AppVersion) + "\n" +
        time + " ppu_loader: ** Segment: p_type=0x1, p_vaddr=0x10000, p_filesz=0x1000, p_memsz=0x1000, flags=0x400005\n" +
        time + " ppu_loader: PPU executable hash: PPU-" + (hash ?? Key.PpuHash) + " (<- 15)\n";

    private uint Get(int offset) => BinaryPrimitives.ReadUInt32BigEndian(_heap.AsSpan(offset));

    private static void Put(byte[] memory, int offset, uint value) =>
        BinaryPrimitives.WriteUInt32BigEndian(memory.AsSpan(offset), value);
}
