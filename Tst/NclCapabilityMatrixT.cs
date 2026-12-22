using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;
using R3Config.Mdl;
using R3Config.Svc;

namespace R3Config.Tests;

// Capability matrix of the bundled NCL corpus, computed from the real parser,
// verifier and static lowerer (no estimates). It proves the boundaries that the
// Track 2 research relies on: every runtime-dependent operation fails closed in
// the static lowerer, non-zero condensed value increments are absent from the
// corpus (so keeping them fail-closed costs no coverage), and every verifier
// static candidate lowers. Set R3_NCL_MATRIX_OUT to a file path to save the
// matrix as markdown.
internal static class NclCapabilityMatrixT
{
    private static readonly NclOpKind[] RuntimeKinds =
    [
        NclOpKind.PointerResolve,
        NclOpKind.CopyBuffer,
        NclOpKind.FindReplace,
        NclOpKind.ConditionalEqual,
        NclOpKind.ConditionalMaskUnset,
        NclOpKind.CopyBytes,
        NclOpKind.Unsupported
    ];

    public static void Run()
    {
        var zipPath = Path.Combine(FindRepo(), "App", "Data", "ncl.zip");
        var opCount = new Dictionary<string, int>();
        var cheatCount = new Dictionary<string, int>();
        var lowered = new Dictionary<string, int>();
        var status = new Dictionary<NclVerifyStat, int>();
        var files = 0;
        var cheats = 0;
        var vincNonZero = 0;
        var condensedOps = 0;
        var runtimeLowered = 0;
        var staticNotLowered = 0;
        var constantLowered = 0;
        using var archive = ZipFile.OpenRead(zipPath);
        foreach (var entry in archive.Entries.Where(item =>
                     item.FullName.EndsWith(".ncl", StringComparison.OrdinalIgnoreCase)))
        {
            NclDoc document;
            using (var stream = entry.Open())
            using (var memory = new MemoryStream())
            {
                stream.CopyTo(memory);
                var text = NclCorpusReader.DecodeText(memory.ToArray(), out _);
                document = NclParser.ReadText(text, entry.FullName, NclDialect.ArtemisPs3);
            }

            files++;
            var verified = NclSemanticVerifier.Verify(document);
            Assert(verified.Items.Count == document.Cheats.Count,
                "Verifier items must align one-to-one with parsed cheats.");
            for (var index = 0; index < document.Cheats.Count; index++)
            {
                var cheat = document.Cheats[index];
                var item = verified.Items[index];
                cheats++;
                status[item.Status] = status.GetValueOrDefault(item.Status) + 1;
                var kinds = new HashSet<string>();
                foreach (var operation in cheat.Operations)
                {
                    var name = operation.Kind.ToString();
                    opCount[name] = opCount.GetValueOrDefault(name) + 1;
                    kinds.Add(name);
                    if (operation is NclCondensedWrite condensed)
                    {
                        condensedOps++;
                        if (condensed.ValueIncrement != 0)
                        {
                            vincNonZero++;
                        }
                    }
                }

                var result = NclStaticLowerer.Lower(cheat);
                foreach (var name in kinds)
                {
                    cheatCount[name] = cheatCount.GetValueOrDefault(name) + 1;
                    if (result.IsOk)
                    {
                        lowered[name] = lowered.GetValueOrDefault(name) + 1;
                    }
                }

                var hasRuntimeKind = cheat.Operations.Any(op => RuntimeKinds.Contains(op.Kind));
                if (hasRuntimeKind && result.IsOk)
                {
                    runtimeLowered++;
                }

                if (item.Status == NclVerifyStat.ConstantRuntimeRequired && result.IsOk)
                {
                    constantLowered++;
                }

                if (item.Status == NclVerifyStat.OfflineStaticCandidate && !result.IsOk)
                {
                    staticNotLowered++;
                }
            }
        }

        Assert(runtimeLowered == 0,
            "A cheat with a runtime-dependent operation must never lower to static bytes.");
        Assert(constantLowered == 0,
            "A constant-write cheat must never lower to a one-shot static patch.");
        Assert(staticNotLowered == 0,
            "Every verifier static candidate must lower (no silent coverage loss).");
        Assert(vincNonZero == 0,
            "The bundled corpus has no condensed write with a non-zero value increment; the increment stays fail-closed at zero coverage cost.");
        Assert(condensedOps > 0, "The corpus must contain condensed writes.");
        // Measured 2026-12-16 from the bundled corpus; a corpus update must
        // re-measure and update these numbers consciously (see NclCorpusGoldenT).
        Assert(files == 2910 && cheats == 34339 && condensedOps == 70,
            "Unexpected corpus size for the capability matrix.");
        Assert(status.GetValueOrDefault(NclVerifyStat.OfflineStaticCandidate) == 21586 &&
               status.GetValueOrDefault(NclVerifyStat.RuntimeEvidenceRequired) == 9551 &&
               status.GetValueOrDefault(NclVerifyStat.ConstantRuntimeRequired) == 27 &&
               status.GetValueOrDefault(NclVerifyStat.OptionSelectionRequired) == 1683 &&
               status.GetValueOrDefault(NclVerifyStat.NonExecutableMetadata) == 1433 &&
               status.GetValueOrDefault(NclVerifyStat.Invalid) == 59,
            "Unexpected verifier status partition for the capability matrix.");
        Assert(cheatCount.GetValueOrDefault("FindReplace") == 8635 &&
               cheatCount.GetValueOrDefault("PointerResolve") == 890 &&
               opCount.GetValueOrDefault("FindReplace") == 11193 &&
               opCount.GetValueOrDefault("PointerResolve") == 3389,
            "Unexpected runtime-operation incidence for the capability matrix.");

        // Negative control: the same lowerer must reject the increment once present.
        var probe = new NclCheat(
            "probe",
            false,
            null,
            [
                new NclCondensedWrite(
                    2, "4 00003000 00000001", 0x3000,
                    new byte[] { 0, 0, 0, 1 }, 4, 2, 1, "41 00000004 00000002")
            ],
            [],
            [],
            []);
        var rejected = NclStaticLowerer.Lower(probe);
        Assert(!rejected.IsOk &&
               rejected.Code == NclStaticLowerCode.UnverifiedValueIncrement,
            "A non-zero condensed value increment must stay fail-closed.");

        var path = Environment.GetEnvironmentVariable("R3_NCL_MATRIX_OUT");
        if (!string.IsNullOrWhiteSpace(path))
        {
            var builder = new StringBuilder();
            builder.AppendLine(CultureInfo.InvariantCulture, $"Files: {files}; cheats: {cheats}");
            builder.AppendLine("| Operation kind | Ops | Cheats containing | Cheats lowered to static |");
            builder.AppendLine("|---|---|---|---|");
            foreach (var name in opCount.Keys.OrderBy(key => key, StringComparer.Ordinal))
            {
                builder.AppendLine(
                    CultureInfo.InvariantCulture,
                    $"| {name} | {opCount[name]} | {cheatCount.GetValueOrDefault(name)} | {lowered.GetValueOrDefault(name)} |");
            }

            builder.AppendLine();
            builder.AppendLine("| Verifier status | Cheats |");
            builder.AppendLine("|---|---|");
            foreach (var pair in status.OrderBy(pair => pair.Key))
            {
                builder.AppendLine(CultureInfo.InvariantCulture, $"| {pair.Key} | {pair.Value} |");
            }

            builder.AppendLine();
            builder.AppendLine(CultureInfo.InvariantCulture, $"Condensed writes: {condensedOps}; non-zero value increment: {vincNonZero}");
            File.WriteAllText(path, builder.ToString());
        }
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
