using R3Config.Mdl;
using R3Config.PineHelper;
using R3Config.Svc.Discovery;

namespace R3Config.Tests;

// R3-B to R3-D on the synthetic game: the pointer found in two boots gives the
// value's offset, the code read through the bridge gives the store, and the
// draft built from it stops the value from falling when the game runs it.
internal static partial class SnapshotBridgeT
{
    private static async Task CodeAuthoring(string root)
    {
        await using var first = new Rig(root, "code-1", code: true);
        await using var second = new Rig(root, "code-2", code: true, heap: 0x3080_0000, time: "0:00:03.000000");
        var one = await first.Session.AcquireAsync(null, CancellationToken.None);
        var two = await second.Session.AcquireAsync(null, CancellationToken.None);
        var module = new GuestScanRange(SyntheticGame.ModuleStart, SyntheticGame.PageSize);
        PointerBoot Boot(GuestSnapshot snapshot, SyntheticGame game) =>
            new(snapshot.CodeSha256!, snapshot.Session, snapshot.TryRead, module, game.Ammo);
        var chain = PointerDiscovery.Find(
                one.TryRead, [module, new GuestScanRange(first.Game.Heap, SyntheticGame.PageSize)], module, first.Game.Ammo,
                GuestPointerWidth.Bits32, new PointerWindow(0, 0x40), 3).Chains
            .Single(item => PointerDiscovery.ConfirmsAcrossBoots(item, Boot(one, first.Game), Boot(two, second.Game)));

        // The code is read once, complete, and its bytes match the helper's own hash.
        var code = new GuestScanRange(SyntheticGame.CodeStart, SyntheticGame.PageSize);
        var image = await PpuCodeReader.ReadAsync(first.Session, [code], 0, CancellationToken.None);
        Assert(image.Sha256 == one.CodeSha256 && image.Length == SyntheticGame.PageSize, "The code image is the code the helper hashed.");
        var again = await PpuCodeReader.ReadAsync(second.Session, [code], 0, CancellationToken.None);
        Assert(again.Sha256 == image.Sha256, "Two boots of one executable give one code image.");

        var ranking = PpuStoreAnalysis.Rank(image, new PpuStoreTarget(4, false, chain.Offsets[^1], null, PpuValueChange.Decrease));
        Assert(ranking.Verdict == PpuRankingVerdict.Leading && ranking.Candidates[0].Address == SyntheticGame.CodeStart + 8,
            "The store of the ammunition leads.");
        var draft = PpuPatchDrafter.Draft(image, ranking.Candidates[0], PpuDraftIntent.KeepFromDecreasing, "Infinite ammunition", "Synthetic Title").Draft
                    ?? throw new InvalidOperationException("No draft.");

        // What a boot with the patch would run: the value stops falling, and
        // the original word brings the old behaviour back.
        first.Game.ShootByCode();
        var before = first.Game.AmmoValue;
        foreach (var word in draft.Words)
        {
            first.Game.WriteCode(word.Address, word.Replacement);
        }

        first.Game.ShootByCode();
        Assert(first.Game.AmmoValue == before, "With the draft, shooting no longer lowers the ammunition.");
        foreach (var word in draft.Words)
        {
            first.Game.WriteCode(word.Address, word.Original);
        }

        first.Game.ShootByCode();
        Assert(first.Game.AmmoValue == before - 1, "Without it, shooting lowers it again.");

        // Bytes that do not hash to what the helper reported are refused.
        var lying = new GuestSnapshotSession(
            new TamperedReader(new PineSnapshotReader(first.Server.Port, Fast),
                data => data.CodeSha256 is null ? data : data with { CodeSha256 = new string('A', 64) }),
            first.Probe, first.Session.Request, CheatProvenance.SyntheticFixture);
        await ErrorAsync(GuestSnapshotError.Incomplete, () => PpuCodeReader.ReadAsync(lying, [code], 0, CancellationToken.None),
            "Code that does not match its hash");

        // A code read across a reboot is refused.
        var stale = await first.Session.AcquireAsync(one, CancellationToken.None);
        first.Game.AppendBoot(first.LogPath, "0:09:00.000000");
        await ErrorAsync(GuestSnapshotError.SessionChanged, () => first.Session.AcquireCodeAsync([code], code, stale.Mark, CancellationToken.None),
            "A code read of an ended boot");
        Console.WriteLine("E PASS: pointer offset, code read through the bridge, leading store and a draft that stops the decrease and undoes.");
    }
}
