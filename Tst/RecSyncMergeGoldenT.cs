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
    private const string ExpectedSummary =
        "first:applied=18,quarantine=17,removals=0;again:applied=0,quarantine=17,removals=0;partial:applied=217,quarantine=3,removals=228";
    private const string ExpectedSha256 = "B705C855A541DCD6162CC1A7A754ED5D64DE9F11DBF8F26C580E3D7CF44449EA";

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
