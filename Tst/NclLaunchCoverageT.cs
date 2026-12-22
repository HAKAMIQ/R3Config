using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using R3Config.Mdl;
using R3Config.Svc;
using R3Config.Vm;

namespace R3Config.Tests;

// Corpus-wide coverage of NCL launch visibility. The expectation is computed
// independently from the raw corpus entries (identity from the file name,
// statuses from the semantic verifier); the actual value comes from the real
// bundled discovery (LookupZip) plus the dialog's own rule. Launch visibility
// is game-driven: any executable definition for the serial in the exact tier or
// the same-serial other-version tier. It never authorizes conversion.
internal static class NclLaunchCoverageT
{
    public static void Run()
    {
        var zipPath = Path.Combine(FindRepo(), "App", "Data", "ncl.zip");
        var sha = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(zipPath)));

        // Oracle: serial -> version -> has an executable definition.
        var oracle = new Dictionary<string, Dictionary<string, bool>>(StringComparer.OrdinalIgnoreCase);
        using (var archive = ZipFile.OpenRead(zipPath))
        {
            foreach (var entry in archive.Entries.Where(item =>
                         item.FullName.EndsWith(".ncl", StringComparison.OrdinalIgnoreCase)))
            {
                NclSourceIdentity identity;
                bool executable;
                try
                {
                    identity = NclParser.ParseIdentity(entry.FullName);
                    using var stream = entry.Open();
                    using var memory = new MemoryStream();
                    stream.CopyTo(memory);
                    var text = NclCorpusReader.DecodeText(memory.ToArray(), out _);
                    var document = NclParser.ReadText(text, entry.FullName, NclDialect.ArtemisPs3);
                    var verified = NclSemanticVerifier.Verify(document);
                    executable = verified.Items.Any(item =>
                        NclImportVm.IsExecutableDefinition(item.Status));
                }
                catch (Exception)
                {
                    continue;
                }

                foreach (var target in identity.Targets)
                {
                    if (!oracle.TryGetValue(target.Serial, out var versions))
                    {
                        oracle[target.Serial] = versions =
                            new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
                    }

                    versions[target.Version] =
                        versions.GetValueOrDefault(target.Version) || executable;
                }
            }
        }

        Assert(oracle.Count > 1000,
            "The corpus must expose well over 1000 serials, got " + oracle.Count + ".");

        var discrepancies = new List<string>();
        var counts = new Dictionary<string, int>();
        void Count(string key) => counts[key] = counts.GetValueOrDefault(key) + 1;

        foreach (var (serial, versions) in oracle.OrderBy(item => item.Key, StringComparer.Ordinal))
        {
            // Points: every declared version, plus a version no source declares.
            var points = versions.Keys
                .Select(version => (Version: version, Declared: true))
                .Append((Version: "99.99", Declared: false))
                .ToArray();
            foreach (var (version, declared) in points)
            {
                var result = NclCorpusReader.LookupZip(zipPath, serial, version, sha);
                var exact = result.Cheats;
                var other = result.OtherVersionCheats;

                // Tier integrity.
                if (exact.Any(item => !item.VersionProven) ||
                    other.Any(item => item.VersionProven || item.CanConvert))
                {
                    discrepancies.Add($"{serial} {version}: tier integrity broken (exact unproven or other-version convertible).");
                }

                var actualVisible =
                    exact.Concat(other).Any(item => NclImportVm.IsExecutableDefinition(item.Status));
                var expectedExact = declared && versions[version];
                var expectedOther = versions
                    .Where(pair => !pair.Key.Equals(version, StringComparison.OrdinalIgnoreCase))
                    .Any(pair => pair.Value);
                var expectedVisible = expectedExact || expectedOther;

                Count(declared
                    ? (exact.Count > 0 ? "exact-tier" : "declared-without-exact-cheats")
                    : (other.Count > 0 ? "other-version-only" : "no-definitions"));
                var exactExecutable = exact.Any(item => NclImportVm.IsExecutableDefinition(item.Status));
                if (actualVisible && !exactExecutable)
                {
                    Count("launch-only-via-other-version-tier");
                }

                if (exact.Count > 0 && !exactExecutable)
                {
                    Count("exact-tier-metadata-only-no-launch-from-exact");
                }

                if (exact.Any(item => !NclImportVm.IsExecutableDefinition(item.Status)))
                {
                    Count("points-with-non-cheat-entries");
                }

                if (result.Conflicts.Count > 0)
                {
                    Count("with-conflicts");
                }

                if (actualVisible != expectedVisible)
                {
                    discrepancies.Add(
                        $"{serial} {version}: expected launch={expectedVisible} actual={actualVisible} " +
                        $"(exact={exact.Count}, other={other.Count}, statuses={string.Join('/', exact.Concat(other).Select(item => item.Status).Distinct())}).");
                }

                if (!declared && exact.Count > 0)
                {
                    discrepancies.Add($"{serial} {version}: undeclared version produced exact cheats.");
                }
            }
        }

        var summary = string.Join(", ", counts.OrderBy(item => item.Key).Select(item => $"{item.Key}={item.Value}"));
        Console.WriteLine($"NCL launch coverage: {oracle.Count} serials; {summary}; discrepancies={discrepancies.Count}.");
        var outPath = Environment.GetEnvironmentVariable("R3_NCL_COVERAGE_OUT");
        if (!string.IsNullOrWhiteSpace(outPath))
        {
            File.WriteAllLines(outPath, [summary, .. discrepancies], new UTF8Encoding(false));
        }

        Assert(discrepancies.Count == 0,
            "Launch visibility discrepancies (" + discrepancies.Count + "): " +
            string.Join(" | ", discrepancies.Take(8)));

        Assert(!NclImportVm.IsExecutableDefinition(NclVerifyStat.NonExecutableMetadata) &&
               !NclImportVm.IsExecutableDefinition(NclVerifyStat.Invalid) &&
               NclImportVm.IsExecutableDefinition(NclVerifyStat.RuntimeEvidenceRequired) &&
               NclImportVm.IsExecutableDefinition(NclVerifyStat.ConstantRuntimeRequired) &&
               NclImportVm.IsExecutableDefinition(NclVerifyStat.OfflineStaticCandidate) &&
               NclImportVm.IsExecutableDefinition(NclVerifyStat.OptionSelectionRequired),
            "Metadata and invalid entries are not cheats; every executable status is.");
        Console.WriteLine("NCL launch visibility corpus coverage PASS.");
    }

    private static string FindRepo()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (Directory.Exists(Path.Combine(dir.FullName, "App", "Ctrl")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        throw new InvalidOperationException("Repository root with App/Ctrl was not found.");
    }

    private static void Assert(bool condition, string message) =>
        TestAssert.Assert(condition, message);
}
