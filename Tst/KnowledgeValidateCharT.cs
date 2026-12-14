using System.IO;
using R3Config.Mdl;
using R3Config.Svc;

namespace R3Config.Tests;

// Characterization of Rpcs3KnowledgeCatalog.Validate (cyclomatic complexity 40,
// the least-tested hotspot in P1). Each rejection branch is reached by one
// mutation of the shipped, valid rpcs3-knowledge.json and must fail with its
// exact message; the accepted edges (optional nulls, exact length limits) must
// pass. This freezes current behavior before any refactor; the behaviors listed
// here were reviewed as required, not as defects.
internal static class KnowledgeValidateCharT
{
    private static string ShippedPath =>
        Path.Combine(AppContext.BaseDirectory, "Data", Rpcs3KnowledgeCatalog.FileName);

    public static void Run()
    {
        var shipped = Rpcs3KnowledgeCatalog.Load(ShippedPath).Document;
        Check(shipped.Sources.Count > 0 && shipped.Settings.Count > 0 && shipped.HistoricalRemovals.Count > 0 &&
              shipped.ThreadScaling.Count > 0 && shipped.CpuTiers.Count > 0,
            "The shipped knowledge file must carry every fact list for this characterization.");
        Rpcs3KnowledgeCatalog.Validate(shipped);

        var source = shipped.Sources[0];
        var setting = shipped.Settings[0];
        var removal = shipped.HistoricalRemovals[0];
        var scaling = shipped.ThreadScaling[0];
        var tier = shipped.CpuTiers[0];
        var hex40 = new string('a', 40);
        var hex64 = new string('b', 64);
        var tooLong = new string('x', 513);

        Rpcs3KnowledgeDocument Sources(params KnowledgeSource[] items) => shipped with { Sources = items };
        Rpcs3KnowledgeDocument Settings(params SettingLifecycleFact[] items) => shipped with { Settings = items };
        Rpcs3KnowledgeDocument Removals(params HistoricalRemovalFact[] items) => shipped with { HistoricalRemovals = items };
        Rpcs3KnowledgeDocument Scaling(params ThreadScalingFact[] items) => shipped with { ThreadScaling = items };
        Rpcs3KnowledgeDocument Tiers(params CpuTierFact[] items) => shipped with { CpuTiers = items };

        var rejected = new (string Case, Rpcs3KnowledgeDocument Document, string Message)[]
        {
            ("schema", shipped with { Schema = 2 }, "Unsupported knowledge schema."),
            ("data version blank", shipped with { DataVersion = " " }, "DataVersion is required."),
            ("data version control", shipped with { DataVersion = "2026\n" }, "DataVersion is too long or contains control characters."),
            ("null list", shipped with { CpuTiers = null! }, "Knowledge lists are required."),
            ("no source", Sources(), "Knowledge carries no source."),
            ("null entry", Settings([null!]), "Knowledge lists must not contain null entries."),
            ("duplicate source id", Sources(source, source), "Knowledge sources must have unique ids."),
            ("source id", Sources(source with { Id = "" }), "Source id is required."),
            ("source kind", Sources(source with { Kind = "" }), "Source kind is required."),
            ("source name", Sources(source with { Name = tooLong }), "Source name is too long or contains control characters."),
            ("source note", Sources(source with { Note = "a\tb" }), "Source note is too long or contains control characters."),
            ("source sha short", Sources(source with { Sha256 = hex40 }), "Source SHA-256 must be 64 hex characters."),
            ("source sha non-hex", Sources(source with { Sha256 = new string('g', 64) }), "Source SHA-256 must be 64 hex characters."),
            ("setting key", Settings(setting with { WikiKey = "" }), "Setting key is required."),
            ("setting display", Settings(setting with { DisplayName = "" }), "Setting display name is required."),
            ("setting evidence", Settings(setting with { Evidence = "" }), "Setting evidence is required."),
            ("build without commit", Settings(setting with { LastChangeBuild = 100, LastChangeCommit = null }), "A setting build and commit must be both proven or both absent."),
            ("commit without build", Settings(setting with { LastChangeBuild = null, LastChangeCommit = hex40 }), "A setting build and commit must be both proven or both absent."),
            ("build not positive", Settings(setting with { LastChangeBuild = 0, LastChangeCommit = hex40 }), "A setting build and commit must be both proven or both absent."),
            ("commit not 40 hex", Settings(setting with { LastChangeBuild = 100, LastChangeCommit = hex64 }), "A setting build and commit must be both proven or both absent."),
            ("setting key case duplicate", Settings(setting with { WikiKey = "Case Key" }, setting with { WikiKey = "CASE KEY" }), "Setting lifecycle keys must be unique."),
            ("removal page", Removals(removal with { Page = "" }), "Removal page is required."),
            ("removal key", Removals(removal with { WikiKey = "" }), "Removal key is required."),
            ("removal basis", Removals(removal with { Basis = "" }), "Removal basis is required."),
            ("removal observed", Removals(removal with { ObservedUntil = "" }), "Removal observed-until is required."),
            ("removal comment length", Removals(removal with { EditComment = new string('c', 301) }), "Removal comment is too long or contains control characters."),
            ("removal reason", Removals(removal with { Reason = UnshippedReason() }), "A removal reason that carries no information must not ship."),
            ("removal duplicate", Removals(removal, removal), "Historical removals must be unique."),
            ("scaling game", Scaling(scaling with { Game = "", WikiPage = null }), "Thread-scaling game is required."),
            ("scaling page mismatch", Scaling(scaling with { WikiPage = scaling.Game + " II" }), "A thread-scaling page must exactly equal its source game name."),
            ("scaling config", Scaling(scaling with { CoreThreadConfig = "" }), "Thread-scaling configuration is required."),
            ("scaling grade", Scaling(scaling with { Grade = "" }), "Thread-scaling grade is required."),
            ("scaling note", Scaling(scaling with { Note = new string('n', 301) }), "Thread-scaling note is too long or contains control characters."),
            ("scaling fps", Scaling(scaling with { FpsTarget = new string('9', 33) }), "Thread-scaling FPS target is too long or contains control characters."),
            ("scaling cores", Scaling(scaling with { Cores = 0 }), "Thread-scaling numbers must be positive."),
            ("scaling threads", Scaling(scaling with { Threads = -1 }), "Thread-scaling numbers must be positive."),
            ("scaling link scheme", Scaling(scaling with { SourceLink = "ftp://example.org/x" }), "A thread-scaling link must be http(s)."),
            ("scaling link relative", Scaling(scaling with { SourceLink = "/sheet" }), "A thread-scaling link must be http(s)."),
            ("tier list", Tiers(tier with { List = "" }), "Tier list is required."),
            ("tier block", Tiers(tier with { Block = "" }), "Tier block is required."),
            ("tier level", Tiers(tier with { Tier = "" }), "Tier level is required."),
            ("tier cpu", Tiers(tier with { Cpu = tooLong }), "Tier CPU is too long or contains control characters."),
        };

        foreach (var (name, document, message) in rejected)
        {
            string? actual = null;
            try
            {
                Rpcs3KnowledgeCatalog.Validate(document);
            }
            catch (Rpcs3KnowledgeRejectedException ex)
            {
                actual = ex.Message;
            }

            Check(actual == message,
                $"Knowledge validation case '{name}' must reject with \"{message}\" but got \"{actual ?? "<accepted>"}\".");
        }

        var accepted = new (string Case, Rpcs3KnowledgeDocument Document)[]
        {
            ("optional nulls", Sources(source with { Note = null, Date = null })),
            ("setting without history", Settings(setting with { LastChangeBuild = null, LastChangeCommit = null })),
            ("text at 512", Sources(source with { Name = new string('x', 512) })),
            ("removal comment at 300", Removals(removal with { EditComment = new string('c', 300) })),
            ("scaling without page, link or numbers", Scaling(scaling with { WikiPage = null, SourceLink = null, Cores = null, Threads = null })),
            ("scaling https link", Scaling(scaling with { SourceLink = "https://example.org/sheet" })),
            ("scaling fps at 32", Scaling(scaling with { FpsTarget = new string('9', 32) })),
            ("empty optional lists", shipped with { Settings = [], HistoricalRemovals = [], ThreadScaling = [], CpuTiers = [] }),
        };

        foreach (var (name, document) in accepted)
        {
            try
            {
                Rpcs3KnowledgeCatalog.Validate(document);
            }
            catch (Rpcs3KnowledgeRejectedException ex)
            {
                throw new InvalidOperationException($"Knowledge validation case '{name}' must be accepted: {ex.Message}");
            }
        }

        Console.WriteLine(
            $"Knowledge validation characterization PASS ({rejected.Length} rejection branches with exact messages, {accepted.Length} accepted edges).");
    }

    private static RemovalReason UnshippedReason() =>
        Enum.GetValues<RemovalReason>().First(reason =>
            reason is not (RemovalReason.ClaimedFixed or RemovalReason.SettingRemoved or RemovalReason.Replaced));

    private static void Check(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }
}
