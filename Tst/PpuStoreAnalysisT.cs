using System.Buffers.Binary;
using System.IO;
using R3Config.Svc.Discovery;

namespace R3Config.Tests;

// R3-C and R3-D on synthetic executables: the store that changes a value,
// deceptive cases, and drafts that are checked and undone byte for byte.
// No game, emulator or file of RPCS3 is touched.
internal static class PpuStoreAnalysisT
{
    private const uint Base = 0x0001_0000;
    private static readonly GuestGameKey Game = new("BLUS30001", "01.00", new string('b', 40));

    public static void Run()
    {
        Decoding();
        Health();
        Ammunition();
        RepeatedOffset();
        SharedFunction();
        PerFrameValue();
        Clamp();
        StaticAddress();
        Boundaries();
        Drafts();
        LiveCodeRanges();
        Reference();
        Indexed();
        BranchConsumers();
        Console.WriteLine("PASS: R3-C ranks the changing store first or says it does not know; R3-D drafts pass the reader and undo exactly.");
    }

    private static void Decoding()
    {
        var subf = PpuDataFlow.Decode(Base, Subf(9, 4, 9));
        Assert(subf.Kind == PpuOperationKind.Subtract && subf.Destination == R(9) && subf.First == R(9) && subf.Second == R(4),
            "subf rD,rA,rB is rB - rA: the minuend is the first source.");
        Assert(PpuDataFlow.Decode(Base, Li(3, -5)) is { Kind: PpuOperationKind.LoadImmediate, Immediate: -5 }, "li is a constant.");
        Assert(PpuDataFlow.Decode(Base, Lis(3, 0x80)) is { Kind: PpuOperationKind.LoadImmediate, Immediate: 0x80_0000 }, "lis shifts its constant.");
        Assert(PpuDataFlow.Decode(Base, Mr(3, 31)) is { Kind: PpuOperationKind.Move } mr && mr.First == R(31) && mr.Destination == R(3), "mr is or rA,rS,rS.");
        Assert(PpuDataFlow.Decode(Base, Or(3, 4, 5)).Kind == PpuOperationKind.Logical, "or with two registers is not a move.");
        Assert(PpuDataFlow.Decode(Base, PpuDataFlow.Nop).Kind == PpuOperationKind.NoRegister, "nop changes no register.");
        Assert(PpuDataFlow.Decode(Base, 0x4E800020).Kind == PpuOperationKind.Return, "blr ends a block.");
        Assert(PpuDataFlow.Decode(Base, 0x4E800421).Kind == PpuOperationKind.Call, "bctrl is a call.");
        Assert(PpuDataFlow.Decode(Base, 0x48000011).Kind == PpuOperationKind.Call, "bl is a call.");
        Assert(PpuDataFlow.Decode(Base, Bge(8)).Kind == PpuOperationKind.ConditionalBranch, "bge is conditional.");
        var fsubs = PpuDataFlow.Decode(Base, Fsubs(0, 0, 1));
        Assert(fsubs.Kind == PpuOperationKind.FloatSubtract && fsubs.First == F(0) && fsubs.Second == F(1), "fsubs frD,frA,frB is frA - frB.");
        Assert(PpuDataFlow.Decode(Base, Stwu(1, 1, -32)) is { Kind: PpuOperationKind.Store } stwu && stwu.Writes(R(1)), "An update store writes its base.");
        Assert(PpuDataFlow.Decode(Base, 0x00000000).Kind == PpuOperationKind.Opaque, "An unknown word is opaque.");
        Assert(PpuDataFlow.Decode(Base, Cmpwi(9, 0)).Kind == PpuOperationKind.Compare, "cmpwi compares.");
        Assert(R(3).Volatile && !R(31).Volatile && F(1).Volatile && !F(14).Volatile, "Registers a call may change.");
    }

    // Damage on a float: lfs, fsubs, stfs to the same slot. Decoys: a reset
    // that stores a constant read from elsewhere, and the same slot copied.
    private static void Health()
    {
        var image = Image(
            Lfs(0, 31, 0x1C), Fsubs(0, 0, 1), Stfs(0, 31, 0x1C), Blr(),
            Lfs(0, 2, 0x100), Stfs(0, 3, 0x1C), Blr(),
            Lfs(0, 3, 0x1C), Stfs(0, 4, 0x1C), Blr());
        var ranking = PpuStoreAnalysis.Rank(image, new PpuStoreTarget(4, true, 0x1C, null, PpuValueChange.Decrease));
        Assert(ranking.Matched == 3 && ranking.Verdict == PpuRankingVerdict.Leading && ranking.Candidates[0].Address == Base + 8,
            $"The damage store leads ({ranking.Verdict}, {Describe(ranking)}).");
        var top = ranking.Candidates[0];
        Assert(top.Source == PpuStoreSource.ReadModifyWrite && top.Change == PpuValueChange.Decrease && top.LoadAddress == Base &&
               top.ChangeAddress == Base + 4 && top.Reasons.Contains(PpuCandidateReason.MatchesObserved), "Its reasons are given.");
        Assert(ranking.Candidates[1].Score < top.Score && ranking.Candidates.All(item => item.Reasons.Count > 0), "Every candidate has a reason.");

        // Without the direction the user saw, the same store is only a candidate.
        var blind = PpuStoreAnalysis.Rank(image, new PpuStoreTarget(4, true, 0x1C, null));
        Assert(blind.Verdict == PpuRankingVerdict.Tied && blind.Candidates[0].Address == Base + 8, "No direction, no leading store: " + Describe(blind));

        // Integer health does not match a float search.
        Assert(PpuStoreAnalysis.Rank(image, new PpuStoreTarget(4, false, 0x1C, null)).Matched == 0, "Width and kind must match.");
    }

    // lwzx/stwx with a constant index: the constant is the offset. An index the
    // code does not fix, the stack and a byte-reversed store are no match.
    private static void Indexed()
    {
        var image = Image(
            Li(10, 0x40), X(9, 3, 10, 23), Addi(9, 9, -1), X(9, 3, 10, 151), Blr(),
            X(9, 3, 11, 151), Blr(),
            Li(10, 0x40), X(9, 1, 10, 151), Blr(),
            Li(10, 0x40), X(9, 3, 10, 662), Blr());
        var ranking = PpuStoreAnalysis.Rank(image, new PpuStoreTarget(4, false, 0x40, null, PpuValueChange.Decrease));
        Assert(ranking is { Verdict: PpuRankingVerdict.Leading, Matched: 1 } && ranking.Candidates[0].Address == Base + 12 &&
               ranking.Candidates[0] is { Source: PpuStoreSource.ReadModifyWrite, Change: PpuValueChange.Decrease },
            $"The indexed decrement leads alone ({ranking.Verdict}, {ranking.Matched}, {Describe(ranking)}).");
        Assert(PpuStoreAnalysis.Rank(image, new PpuStoreTarget(4, false, 0x44, null)).Matched == 0, "Another constant is another slot.");
    }

    // A flag that is loaded, compared and branched on; a compare without a
    // branch and a load from another slot are none.
    private static void BranchConsumers()
    {
        var image = Image(
            Lwz(9, 3, 0x20), Cmpwi(9, 0), Bge(8), Blr(),
            Lwz(9, 3, 0x20), Cmpwi(9, 0), Blr(),
            Lwz(9, 3, 0x24), Cmpwi(9, 0), Bge(8), Blr());
        var found = PpuStoreAnalysis.Consumers(image, new PpuStoreTarget(4, false, 0x20, null));
        Assert(found.Count == 1 && found[0] == new PpuBranchConsumer(Base, Base + 4, Base + 8, Bge(8)), $"One test of the flag is found ({found.Count}).");
    }

    private static void Ammunition()
    {
        var image = Image(
            Lwz(9, 3, 0x40), Addi(9, 9, -1), Stw(9, 3, 0x40), Blr(),
            Lwz(9, 4, 0x40), Addi(9, 9, 1), Stw(9, 4, 0x40), Blr());
        var down = PpuStoreAnalysis.Rank(image, new PpuStoreTarget(4, false, 0x40, null, PpuValueChange.Decrease));
        Assert(down.Verdict == PpuRankingVerdict.Leading && down.Candidates[0].Address == Base + 8 &&
               down.Candidates[1].Reasons.Contains(PpuCandidateReason.OpposesObserved), "Shooting leads; the pickup opposes what was seen.");

        // Without a direction both change the slot by a constant: no guess.
        var unknown = PpuStoreAnalysis.Rank(image, new PpuStoreTarget(4, false, 0x40, null));
        Assert(unknown.Verdict == PpuRankingVerdict.Tied, "Two equal stores: the program does not know.");
        Assert(down.Candidates[1].Score < unknown.Candidates.Min(item => item.Score),
            "A store that goes against what was seen counts less than one nobody saw: " + Describe(down));
    }

    // Two classes keep different values at the same offset with the same code.
    private static void RepeatedOffset()
    {
        var image = Image(
            Lwz(9, 3, 0x40), Addi(9, 9, -1), Stw(9, 3, 0x40), Blr(),
            Lwz(8, 30, 0x40), Addi(8, 8, -1), Stw(8, 30, 0x40), Blr());
        var ranking = PpuStoreAnalysis.Rank(image, new PpuStoreTarget(4, false, 0x40, null, PpuValueChange.Decrease));
        Assert(ranking.Verdict == PpuRankingVerdict.Tied && ranking.Candidates[0].Score == ranking.Candidates[1].Score,
            "A repeated offset is a tie, never a choice.");
    }

    // One damage function for every character: found, and marked as maybe shared.
    private static void SharedFunction()
    {
        var image = Image(Lwz(9, 3, 0x30), Subf(9, 4, 9), Stw(9, 3, 0x30), Blr());
        var ranking = PpuStoreAnalysis.Rank(image, new PpuStoreTarget(4, false, 0x30, null, PpuValueChange.Decrease));
        Assert(ranking.Verdict == PpuRankingVerdict.Leading && ranking.Candidates[0].Reasons.Contains(PpuCandidateReason.MayBeShared),
            "A shared function is still the writer, and says it may be shared.");
        var draft = PpuPatchDrafter.Draft(image, ranking.Candidates[0], PpuDraftIntent.KeepFromDecreasing, "Health", "Synthetic Title");
        Assert(draft.Draft is { MayBeShared: true }, "Its draft carries the warning to the field check.");
    }

    // A shown value computed from another one every frame: no store is a change of the value itself.
    private static void PerFrameValue()
    {
        var image = Image(Lwz(9, 3, 0x10), Mulli(9, 9, 3), Stw(9, 3, 0x44), Blr(), Lwz(0, 3, 0x48), Stw(0, 3, 0x44), Blr());
        var ranking = PpuStoreAnalysis.Rank(image, new PpuStoreTarget(4, false, 0x44, null, PpuValueChange.Decrease));
        Assert(ranking.Verdict != PpuRankingVerdict.Leading && ranking.Candidates.All(item => item.Source != PpuStoreSource.ReadModifyWrite),
            "A value computed from another is never a leading writer.");
        Assert(PpuPatchDrafter.Draft(image, ranking.Candidates[0], PpuDraftIntent.KeepFromDecreasing, "Shown", "Synthetic Title").Refusal ==
               PpuDraftRefusal.NotDecreasing, "And no draft is made from it.");
    }

    // value = max(value - damage, 0): the constant on one path does not hide the change.
    private static void Clamp()
    {
        var image = Image(Lwz(9, 3, 0x40), Subf(9, 4, 9), Cmpwi(9, 0), Bge(8), Li(9, 0), Stw(9, 3, 0x40), Blr());
        var ranking = PpuStoreAnalysis.Rank(image, new PpuStoreTarget(4, false, 0x40, null, PpuValueChange.Decrease));
        Assert(ranking.Candidates[0] is { Source: PpuStoreSource.ReadModifyWrite, Change: PpuValueChange.Decrease } top &&
               top.Reasons.Contains(PpuCandidateReason.Clamped), "A clamped change is still the change.");
    }

    private static void StaticAddress()
    {
        var image = Image(Lis(9, 0x80), Lwz(8, 9, 0x1234), Addi(8, 8, -1), Stw(8, 9, 0x1234), Blr(), Lwz(0, 3, 0x1234), Stw(0, 4, 0x1234), Blr());
        var ranking = PpuStoreAnalysis.Rank(image, new PpuStoreTarget(4, false, null, 0x0080_1234, PpuValueChange.Decrease));
        Assert(ranking.Matched == 1 && ranking.Candidates[0].Address == Base + 12 && ranking.Verdict == PpuRankingVerdict.Leading,
            "A fixed address is matched through the constant base; other bases are not.");
    }

    private static void Boundaries()
    {
        // The stack is never the object, an update store is reported, and a
        // value from before a return is not followed.
        var image = Image(Lwz(9, 1, 0x40), Addi(9, 9, -1), Stw(9, 1, 0x40), Addi(9, 9, -1), Blr(), Stw(9, 3, 0x40), Blr(),
            Lwz(9, 3, 0x40), Addi(9, 9, -1), Stwu(9, 3, 0x40), Blr());
        var ranking = PpuStoreAnalysis.Rank(image, new PpuStoreTarget(4, false, 0x40, null, PpuValueChange.Decrease));
        Assert(ranking.Matched == 2 && ranking.Candidates.All(item => item.Address != Base + 8), "Stack stores are excluded.");
        Assert(ranking.Candidates.Single(item => item.Address == Base + 20).Reasons.Contains(PpuCandidateReason.SourceNotFollowed),
            "A block start stops the search.");
        var update = ranking.Candidates.Single(item => item.UpdatesBase);
        Assert(PpuPatchDrafter.Draft(image, update, PpuDraftIntent.KeepFromDecreasing, "Ammo", "Synthetic Title").Refusal == PpuDraftRefusal.UpdatesBase,
            "An update store cannot be removed.");
        Throws<ArgumentException>(() => PpuStoreAnalysis.Rank(image, new PpuStoreTarget(3, false, 0x40, null)));
        Throws<ArgumentException>(() => PpuStoreAnalysis.Rank(image, new PpuStoreTarget(4, false, 0x40, 0x1000)));
    }

    private static void Drafts()
    {
        var words = new uint[] { Lwz(9, 3, 0x40), Addi(9, 9, -1), Stw(9, 3, 0x40), Blr(), Lwz(9, 3, 0x50), Addi(9, 9, 100), Stw(9, 3, 0x50), Blr(),
            Lwz(9, 3, 0x54), Addi(9, 9, 20000), Stw(9, 3, 0x54), Blr() };
        var image = Image(words);
        var ammo = PpuStoreAnalysis.Rank(image, new PpuStoreTarget(4, false, 0x40, null, PpuValueChange.Decrease)).Candidates[0];
        var result = PpuPatchDrafter.Draft(image, ammo, PpuDraftIntent.KeepFromDecreasing, "Infinite \"ammo\"", "Synthetic® Title \\ 2");
        Assert(result.Draft is { } draft && draft.Words.Single() == new PpuPatchWord(Base + 8, Stw(9, 3, 0x40), PpuDataFlow.Nop) &&
               draft.CodeSha256 == image.Sha256 && draft.Game == Game && draft.Yaml.Contains("PPU-" + Game.PpuHash, StringComparison.Ordinal) &&
               draft.Yaml.Contains("0x00010008=0x91230040", StringComparison.Ordinal),
            $"The ammunition draft removes the store and keeps the original word ({result.Refusal}).");
        Assert(PpuPatchDrafter.Validates(result.Draft!.Yaml, Game) && PpuPatchDrafter.RoundTrips(image, result.Draft.Words),
            "It passes the patch reader and undoes to the same image.");
        Assert(!PpuPatchDrafter.Validates(result.Draft.Yaml, Game with { AppVersion = "01.01" }), "It names exactly one version.");
        Assert(!PpuPatchDrafter.RoundTrips(image, [new PpuPatchWord(Base + 8, 0x12345678, PpuDataFlow.Nop)]), "A wrong original never round-trips.");

        var money = PpuStoreAnalysis.Rank(image, new PpuStoreTarget(4, false, 0x50, null, PpuValueChange.Increase)).Candidates[0];
        var doubled = PpuPatchDrafter.Draft(image, money, PpuDraftIntent.DoubleIncrease, "Double money", "Synthetic Title");
        Assert(doubled.Draft is { } gain && gain.Words.Single() == new PpuPatchWord(Base + 20, Addi(9, 9, 100), Addi(9, 9, 200)),
            $"Money gained by a constant is doubled at its addition ({doubled.Refusal}).");
        Assert(PpuPatchDrafter.Draft(image, money, PpuDraftIntent.KeepFromDecreasing, "Money", "Synthetic Title").Refusal == PpuDraftRefusal.NotDecreasing,
            "An increase is never removed as a decrease.");

        // li r9,0; stw r9,0x60(r3): the code does not say that this clears a
        // flag. Only a watched, read-back clear at this very store does.
        var clears = Image(Li(9, 0), Stw(9, 3, 0x60), Blr());
        var flag = PpuStoreAnalysis.Rank(clears, new PpuStoreTarget(4, false, 0x60, null, PpuValueChange.Decrease)).Candidates[0];
        var seen = flag with { Change = PpuValueChange.Decrease };
        var writer = new PpuWriterEvidence(flag.Address, flag.Word, 3, 0, [], PpuWriteEffect.Decrease, null, false, 2, 0, PpuWriteShape.Flag);
        PpuDraftResult Flag(PpuWriterEvidence? proven) =>
            PpuPatchDrafter.Draft(clears, seen, PpuDraftIntent.KeepFromDecreasing, "Ability", "Synthetic Title", proven);
        Assert(Flag(writer).Draft is { } kept && kept.Words.Single() == new PpuPatchWord(Base + 4, Stw(9, 3, 0x60), PpuDataFlow.Nop),
            "A proved clear is removed.");
        Assert(new[] { null, writer with { ConfirmedWrites = 0 }, writer with { ContradictedWrites = 1 }, writer with { OtherHits = 1 },
                       writer with { StoreAddress = Base }, writer with { Word = 0 }, writer with { Effect = PpuWriteEffect.Increase } }
                   .All(item => Flag(item).Refusal == PpuDraftRefusal.NotDecreasing),
            "Without exactly that proof there is no draft.");
        var large = PpuStoreAnalysis.Rank(image, new PpuStoreTarget(4, false, 0x54, null, PpuValueChange.Increase)).Candidates[0];
        Assert(PpuPatchDrafter.Draft(image, large, PpuDraftIntent.DoubleIncrease, "Double", "Synthetic Title").Refusal == PpuDraftRefusal.IncreaseTooLarge,
            "A doubled constant that does not fit is refused.");

        var patched = new PpuCodeImage(Game, image.Segments, patchesApplied: 1);
        Assert(PpuPatchDrafter.Draft(patched, ammo, PpuDraftIntent.KeepFromDecreasing, "Ammo", "Synthetic Title").Refusal == PpuDraftRefusal.CodeAlreadyPatched,
            "Code that RPCS3 already patched is not the file's own.");
        var other = Image(words.Select((word, index) => index == 2 ? Stw(9, 3, 0x44) : word).ToArray());
        Assert(PpuPatchDrafter.Draft(other, ammo, PpuDraftIntent.KeepFromDecreasing, "Ammo", "Synthetic Title").Refusal == PpuDraftRefusal.WordMismatch,
            "A candidate of other code is refused.");
        var unnamed = new PpuCodeImage(new GuestGameKey("BLUS30001", "01.00", new string('0', 40)), image.Segments);
        Assert(PpuPatchDrafter.Draft(unnamed, ammo, PpuDraftIntent.KeepFromDecreasing, "Ammo", "Synthetic Title").Refusal == PpuDraftRefusal.InvalidIdentity,
            "The patch reader drops an all-zero hash, so no draft is made for one.");
        Assert(PpuPatchDrafter.Draft(image, ammo, PpuDraftIntent.KeepFromDecreasing, "Bad\nname", "Synthetic Title").Refusal == PpuDraftRefusal.InvalidIdentity,
            "Names stay on one line.");

        // A line separator is not a control character, but the patch reader
        // refuses it: the reader decides, not the text check.
        Assert(PpuPatchDrafter.Draft(image, ammo, PpuDraftIntent.KeepFromDecreasing, "Ammo\u2028", "Synthetic Title").Refusal == PpuDraftRefusal.ValidatorRejected,
            "A draft the patch reader refuses is never shown.");
    }

    // The live reader takes the code segments of the main executable from the
    // log, and counts the patches RPCS3 applied to it.
    private static void LiveCodeRanges()
    {
        var root = Path.Combine(Path.GetTempPath(), "R3CodeRanges-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "log"));
        Directory.CreateDirectory(Path.Combine(root, "config"));
        try
        {
            var hash = new string('c', 40);
            File.WriteAllText(Path.Combine(root, "config", "ipc.yml"), "IPC Server enabled: true\nIPC Port: 28012\n");
            File.WriteAllText(Path.Combine(root, "log", "RPCS3.log"),
                "0:00:00.000000 RPCS3 v0.0.0 synthetic log\n" +
                "0:00:01.000000 SYS: Title: Synthetic Title\n" +
                "0:00:01.000000 SYS: Serial: BLUS30001\n" +
                "0:00:01.000000 SYS: Version: APP_VER=01.00 VERSION=01.00\n" +
                "0:00:01.000000 ppu_loader: ** Segment: p_type=0x1, p_vaddr=0x10000, p_filesz=0xb3cde4, p_memsz=0xb3cde4, flags=0x400005\n" +
                "0:00:01.000000 ppu_loader: ** Segment: p_type=0x1, p_vaddr=0xb50000, p_filesz=0x88e1c, p_memsz=0x15e318, flags=0x600006\n" +
                "0:00:01.000000 ppu_loader: ** Segment: p_type=0x1, p_vaddr=0x1000000, p_filesz=0x100, p_memsz=0x100, flags=0x600007\n" +
                "0:00:01.000000 ppu_loader: PPU executable hash: PPU-" + hash + " (<- 15)\n" +
                "0:00:01.000000 PAT: Applied patch (hash='PPU-" + hash + "', description='Skip Intro', author='x', patch_version='1.0', file_version='1.2') (<- 1)\n" +
                "0:00:01.000000 PAT: Applied patch (hash='PPU-" + new string('d', 40) + "', description='Other', author='x', patch_version='1.0', file_version='1.2') (<- 1)\n" +
                "0:00:01.000000 ppu_loader: ** Segment: p_type=0x1, p_vaddr=0x3000, p_filesz=0x10a0, p_memsz=0x10a0, flags=0x400005\n");
            var reader = new GuestLiveGameReader(() => [new GuestEmulator(4242, DateTime.UtcNow.AddMinutes(-1), root)], _ => true);
            var seen = reader.Observe();
            Assert(seen.Game is { } game, $"The synthetic game is seen ({seen.State}).");
            Assert(seen.Game!.Code.SequenceEqual([new GuestScanRange(0x10000, 0xb3cde8)]) &&
                   seen.Game.Data.SequenceEqual([new GuestScanRange(0xb50000, 0x15e318), new GuestScanRange(0x1000000, 0x100)]) &&
                   seen.Game.PatchesApplied == 1,
                $"Code {string.Join(",", seen.Game.Code)}, patches {seen.Game.PatchesApplied}: whole words, writable segments are data, " +
                "module segments left out, other hashes not counted.");
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    // The reference measurement on a cheat file whose answers are known: a
    // patch on the arithmetic, a hook over the store, and a function that is
    // made to return at once (no store to rank).
    private static void Reference()
    {
        var hash = new string('b', 40);
        var image = Image(
            Lwz(9, 3, 0x40), Addi(9, 9, -1), Stw(9, 3, 0x40), Blr(),
            Lwz(0, 4, 0x40), Stw(0, 3, 0x40), Blr(),
            Lwz(9, 3, 0x40), Addi(9, 9, 5), Stw(9, 3, 0x40), Blr());
        var yaml = string.Join('\n',
            "Version: 1.2",
            $"PPU-{hash}:",
            "  Health Never Decreases:",
            "    Patch:",
            "    - - load",
            "      - - - be32",
            "          - 0x00010004",
            "          - 0x39290000",
            $"PPU-{hash}__r3config_duplicate_2:",
            "  Infinite Health (cave):",
            "    Patch:",
            "    - - be32",
            "      - 0x00010008",
            "      - 0x48001000",
            "    - - be32",
            "      - 0x00011008",
            "      - 0x91230040",
            $"PPU-{hash}__r3config_duplicate_3:",
            "  Invincibility:",
            "    Patch:",
            "    - [ be32, 0x00010000, 0x4E800020 ]",
            $"PPU-{new string('c', 40)}:",
            "  Other Game:",
            "    Patch:",
            "    - [ be32, 0x00010000, 0x60000000 ]",
            "");
        var patches = PpuReferenceCheck.Load(yaml, hash);
        Assert(patches.Count == 3 && patches[0].Words.Single().Address == 0x0001_0004 && patches[1].Words.Count == 2,
            "Patches of this hash only, nested load groups included: " + patches.Count);
        var report = PpuReferenceCheck.Evaluate(image, patches);
        var health = report.Cases.Single(item => item.Patch == "Health Never Decreases");
        var cave = report.Cases.Single(item => item.Patch.StartsWith("Infinite", StringComparison.Ordinal));
        var invincible = report.Cases.Single(item => item.Patch == "Invincibility");
        Assert(health.Truth == 0x0001_0008 && health.Outcome == PpuReferenceOutcome.Top1 && health.Claimed && !health.ClaimWrong,
            "A patch on the subtraction measures the store after it: " + health);
        Assert(cave.Truth == 0x0001_0008 && cave.Outcome == PpuReferenceOutcome.Top1,
            "Only the hook site of a cave counts, not the cave's own words: " + cave);
        Assert(invincible.Outcome == PpuReferenceOutcome.Top1 || invincible.Outcome == PpuReferenceOutcome.NotStoreBased,
            "A return at the start is measured as what it replaces: " + invincible);
        Assert(report.Measured >= 2 && report.WrongClaims == 0 && report.InTopFive >= 2, "Two measured, none falsely certain.");
    }

    private static PpuCodeImage Image(params uint[] words)
    {
        var bytes = new byte[words.Length * 4];
        for (var index = 0; index < words.Length; index++)
        {
            BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(index * 4), words[index]);
        }

        return new PpuCodeImage(Game, [new PpuCodeSegment(Base, bytes)]);
    }

    private static string Describe(PpuStoreRanking ranking) =>
        string.Join("; ", ranking.Candidates.Select(item => $"{item.Address:X}:{item.Score}:{item.Source}"));

    private static PpuRegister R(int number) => new(number, false);

    private static PpuRegister F(int number) => new(number, true);

    private static uint D(uint opcode, int rt, int ra, int value) => unchecked((opcode << 26) | ((uint)rt << 21) | ((uint)ra << 16) | (ushort)(short)value);

    private static uint X(int rt, int ra, int rb, uint xo) => (31u << 26) | ((uint)rt << 21) | ((uint)ra << 16) | ((uint)rb << 11) | (xo << 1);

    internal static uint Lwz(int rt, int ra, int offset) => D(32, rt, ra, offset);

    internal static uint Stw(int rs, int ra, int offset) => D(36, rs, ra, offset);

    private static uint Stwu(int rs, int ra, int offset) => D(37, rs, ra, offset);

    private static uint Lfs(int frt, int ra, int offset) => D(48, frt, ra, offset);

    private static uint Stfs(int frs, int ra, int offset) => D(52, frs, ra, offset);

    internal static uint Addi(int rt, int ra, int value) => D(14, rt, ra, value);

    private static uint Li(int rt, int value) => D(14, rt, 0, value);

    private static uint Lis(int rt, int value) => D(15, rt, 0, value);

    private static uint Mulli(int rt, int ra, int value) => D(7, rt, ra, value);

    private static uint Cmpwi(int ra, int value) => D(11, 0, ra, value);

    private static uint Subf(int rt, int ra, int rb) => X(rt, ra, rb, 40);

    private static uint Mr(int ra, int rs) => X(rs, ra, rs, 444);

    private static uint Or(int ra, int rs, int rb) => X(rs, ra, rb, 444);

    private static uint Fsubs(int frt, int fra, int frb) => (59u << 26) | ((uint)frt << 21) | ((uint)fra << 16) | ((uint)frb << 11) | (20u << 1);

    private static uint Bge(int displacement) => unchecked((16u << 26) | (4u << 21) | (ushort)displacement);

    internal static uint Blr() => 0x4E800020;

    private static void Throws<TException>(Action action)
        where TException : Exception
    {
        try
        {
            action();
        }
        catch (TException)
        {
            return;
        }

        throw new InvalidOperationException("Expected " + typeof(TException).Name + ".");
    }

    private static void Assert(bool condition, string message) => TestAssert.Assert(condition, message);
}
