using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using R3Config.Mdl;
using R3Config.Svc;

namespace R3Config.Tests;

// Golden characterization of NclParser (ParseCheat is the P1 complexity
// hotspot) over every entry of the shipped App/Data/ncl.zip. The canonical
// form holds each entry's cheats (name, state, author, every op with its
// runtime type and fields, options, notes, diagnostics) and the document
// diagnostics; its SHA-256 and the per-code diagnostic counts are pinned.
// Any parser behavior change over the real corpus fails here and must be
// reviewed: update the pins only when the change is intended.
// R3_GOLDEN_PRINT=1 prints the current values instead of failing.
internal static class NclCorpusGoldenT
{
    private const int ExpectedEntries = 2910;
    private const string ExpectedSha256 = "9AF8E7E8212ACEB44401DA9730CABE6B3BEA822A02B52184CCF2F1DB5D3EF151";
    private const string ExpectedSummary =
        "cheats=33865;ops=142701;windows1252=46;Error:NCL001=497;Error:NCL002=127;Error:NCL010=18964;Error:NCL011=22178;Error:NCL012=311;Error:NCL013=1072;Error:NCL014=123;Error:NCL016=22;Error:NCL017=148;Error:NCL018=654;Error:NCL019=600;Error:NCL020=70;Error:NCL021=16;Error:NCL022=37;Warning:NCL023=1861";

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = false };

    public static void Run()
    {
        var zip = Path.Combine(AppContext.BaseDirectory, "Data", "ncl.zip");
        using var archive = ZipFile.OpenRead(zip);
        var entries = archive.Entries
            .Where(entry => entry.FullName.EndsWith(".ncl", StringComparison.OrdinalIgnoreCase))
            .OrderBy(entry => entry.FullName, StringComparer.Ordinal)
            .ToList();

        var strict = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
        var canonical = new StringBuilder();
        var codes = new SortedDictionary<string, int>(StringComparer.Ordinal);
        int cheats = 0, ops = 0, legacy = 0;
        foreach (var entry in entries)
        {
            string text;
            bool windows1252;
            using (var stream = entry.Open())
            using (var buffer = new MemoryStream())
            {
                stream.CopyTo(buffer);
                text = NclCorpusReader.DecodeText(buffer.ToArray(), out windows1252);
            }

            if (windows1252)
            {
                legacy++;
            }

            var document = NclParser.ReadText(text, entry.FullName);
            canonical.Append(entry.FullName).Append('\t').Append(windows1252 ? "cp1252" : "utf8").Append('\t')
                .Append(document.Format).Append('\t').Append(document.Dialect).Append('\n');
            foreach (var diag in document.Diags)
            {
                Count(codes, diag);
                canonical.Append(" D ").Append(JsonSerializer.Serialize(diag, Json)).Append('\n');
            }

            foreach (var cheat in document.Cheats)
            {
                cheats++;
                canonical.Append(" C ").Append(JsonSerializer.Serialize(
                    new { cheat.Name, cheat.ConstantWrite, cheat.Author, cheat.Dialect, cheat.Notes }, Json)).Append('\n');
                foreach (var op in cheat.Operations)
                {
                    ops++;
                    canonical.Append("  O ").Append(op.GetType().Name).Append(' ')
                        .Append(JsonSerializer.Serialize(op, op.GetType(), Json)).Append('\n');
                }

                canonical.Append("  P ").Append(JsonSerializer.Serialize(cheat.Options, cheat.Options?.GetType() ?? typeof(object), Json)).Append('\n');
                foreach (var diag in cheat.Diags)
                {
                    Count(codes, diag);
                    canonical.Append("  D ").Append(JsonSerializer.Serialize(diag, Json)).Append('\n');
                }
            }
        }

        var sha = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical.ToString())));
        var summary = $"cheats={cheats};ops={ops};windows1252={legacy};" +
                      string.Join(';', codes.Select(pair => $"{pair.Key}={pair.Value}"));

        if (Environment.GetEnvironmentVariable("R3_GOLDEN_PRINT") == "1")
        {
            Console.WriteLine($"NCL golden: entries={entries.Count} sha256={sha}");
            Console.WriteLine($"NCL golden summary: {summary}");
            return;
        }

        Check(entries.Count == ExpectedEntries, $"NCL golden: the shipped corpus must hold {ExpectedEntries} entries, found {entries.Count}.");
        Check(summary == ExpectedSummary, $"NCL golden: parser counts changed.\nExpected: {ExpectedSummary}\nActual:   {summary}");
        Check(sha == ExpectedSha256, $"NCL golden: parser output over the shipped corpus changed (SHA-256 {sha}).");
        Console.WriteLine($"NCL parser golden PASS ({entries.Count} corpus entries, {cheats} cheats, {ops} ops, SHA-256 pinned).");
    }

    private static void Count(SortedDictionary<string, int> codes, NclDiag diag)
    {
        var key = $"{diag.Severity}:{diag.Code}";
        codes[key] = codes.TryGetValue(key, out var value) ? value + 1 : 1;
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }
}
