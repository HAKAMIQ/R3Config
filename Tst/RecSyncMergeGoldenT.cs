using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using R3Config.Mdl;
using R3Config.Svc;

namespace R3Config.Tests;

// Golden characterization of RecSyncMerge.ApplyConfigApi (a P1 complexity
// hotspot) with the shipped cat.json baseline and the recorded config API
// fixture. Three steps are pinned: a first apply into an empty store, a
// re-apply of the same snapshot (must change nothing), and an apply of a
// snapshot with the first 40 games only. Each step's full result (store,
// applied, quarantine, removals) is serialized and hashed. RecSyncT keeps
// the rule-by-rule tests; this freezes the combined output before any
// refactor. The 40-game step is treated as a whole snapshot here (removals);
// RecSyncService rejects such partial responses before merge (RecSyncT
// Failures "partial"), so that guard is not this method's job.
// R3_GOLDEN_PRINT=1 prints the current values instead of failing.
internal static class RecSyncMergeGoldenT
{
    // Re-pinned 2026-12-15 for the five build-gated Config API keys (was
    // first 18/17, again 0/17, partial 217/3/228, SHA-256 B705C855...449EA).
    // Item-level replay of old (9da9432) and new Core on this fixture:
    //   first: the 6 fixture values of the five keys (BCES00009 HDD + BD-ROM,
    //     BLES00978 BD-ROM, BCAS20108 and BCES00569 Blit, BLES01236 MFC) move
    //     from UnsupportedSetting to Added; nothing else changes.
    //   partial: the 3 UnsupportedSetting items inside the first 40 games are
    //     gone; 6 removals are added for games outside them that are no longer
    //     partial (BCES00569 x4, BLES00978, BLES01236), because a partial
    //     previous snapshot was never diffed. Production rejects such a partial
    //     response before merge (see the class comment).
    private const string ExpectedSummary =
        "first:applied=24,quarantine=11,removals=0;again:applied=0,quarantine=11,removals=0;partial:applied=223,quarantine=0,removals=234";
    private const string ExpectedSha256 = "ACA9E724B36626E184AD6739BFE4838E8B83AE94D3D5E6E23DEBE72A0A4A552A";

    private static readonly DateTimeOffset Now = new(2026, 10, 20, 12, 0, 0, TimeSpan.Zero);

    public static void Run()
    {
        var baseline = RecSvc.Load(Path.Combine(AppContext.BaseDirectory, "Data", "cat.json"));
        var snapshot = ConfigApiParser.Parse(File.ReadAllBytes(Path.Combine(RepoRoot(), "Tst", "Fixtures", "RecSync", "config-api-v1.json")));
        var empty = RecSyncStoreData.Empty(baseline.Info.SrcHash, baseline.Info.DataVer);

        var first = RecSyncMerge.ApplyConfigApi(baseline, empty, snapshot, Now);
        var again = RecSyncMerge.ApplyConfigApi(baseline, first.Store, snapshot, Now.AddDays(1));
        var partialSnapshot = snapshot with { Games = [.. snapshot.Games.Take(40)] };
        var partial = RecSyncMerge.ApplyConfigApi(baseline, first.Store, partialSnapshot, Now.AddDays(2));

        Check(again.Applied.Count == 0, $"RecSync golden: re-applying the same snapshot must apply nothing (applied {again.Applied.Count}).");

        var canonical = new StringBuilder();
        foreach (var (name, result) in new[] { ("first", first), ("again", again), ("partial", partial) })
        {
            canonical.Append(name).Append('\n').Append(JsonSerializer.Serialize(result)).Append('\n');
        }

        var sha = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical.ToString())));
        var summary = string.Join(';', new[] { ("first", first), ("again", again), ("partial", partial) }
            .Select(step => $"{step.Item1}:applied={step.Item2.Applied.Count},quarantine={step.Item2.Quarantine.Count},removals={step.Item2.Removals}"));

        if (Environment.GetEnvironmentVariable("R3_GOLDEN_PRINT") == "1")
        {
            Console.WriteLine($"RecSync golden: sha256={sha}");
            Console.WriteLine($"RecSync golden summary: {summary}");
            return;
        }

        Check(summary == ExpectedSummary, $"RecSync golden: merge counts changed.\nExpected: {ExpectedSummary}\nActual:   {summary}");
        Check(sha == ExpectedSha256, $"RecSync golden: merge output changed (SHA-256 {sha}).");
        Console.WriteLine($"RecSync merge golden PASS ({summary}; SHA-256 pinned).");
    }

    private static string RepoRoot()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null && !File.Exists(Path.Combine(current.FullName, "R3Cfg.slnx")))
        {
            current = current.Parent;
        }

        return current?.FullName ?? throw new InvalidOperationException("RecSync golden: repository root not found.");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }
}
