using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;
using R3Config.Mdl;
using R3Config.Svc;

namespace R3Config.Tests;

// Opcode B coverage of the bundled NCL corpus measured through the offline
// reference model and qualifier (no estimates, no image evidence). Without
// executable-image evidence no cheat may be proven; the test pins how many
// remain evidence-required and why the rest are rejected. Two synthetic
// images show what evidence would change. Set R3_NCL_FINDREPLACE_OUT to a file
// path to save the measurement as markdown.
internal static class NclFindReplaceCoverageT
{
    public static void Run()
    {
        var zipPath = Path.Combine(FindRepo(), "App", "Data", "ncl.zip");
        var withSource = new Dictionary<NclFindReplaceStatus, int>();
        var withoutSource = new Dictionary<NclFindReplaceStatus, int>();
        var normalized = new Dictionary<NclFindReplaceStatus, int>();
        var hazards = 0;
        var reasons = new Dictionary<NclFindReplaceReason, int>();
        var defects = new Dictionary<NclFindReplaceDefect, int>();
        var opDefects = new Dictionary<NclFindReplaceDefect, int>();
        var evidence = new Dictionary<NclFindReplaceEvidence, int>();
        var windowEnds = new Dictionary<ulong, int>();
        var bFiles = new HashSet<string>(StringComparer.Ordinal);
        var cheats = 0;
        var bCheats = 0;
        var bOps = 0;
        var lowered = 0;
        var rawMismatch = 0;
        var identical = new SortedDictionary<string, int>(StringComparer.Ordinal);
        (NclCheat Cheat, NclVerifyStat Status, string[] Lines)? standard = null;

        using var archive = ZipFile.OpenRead(zipPath);
        foreach (var entry in archive.Entries.Where(item =>
                     item.FullName.EndsWith(".ncl", StringComparison.OrdinalIgnoreCase)))
        {
            string text;
            using (var stream = entry.Open())
            using (var memory = new MemoryStream())
            {
                stream.CopyTo(memory);
                text = NclCorpusReader.DecodeText(memory.ToArray(), out _);
            }

            var document = NclParser.ReadText(text, entry.FullName, NclDialect.ArtemisPs3);
            var lines = Normalize(text).Split('\n');
            var verified = NclSemanticVerifier.Verify(document);
            Assert(verified.Items.Count == document.Cheats.Count,
                "Verifier items must align one-to-one with parsed cheats.");
            for (var index = 0; index < document.Cheats.Count; index++)
            {
                var cheat = document.Cheats[index];
                cheats++;
                var ops = cheat.Operations.OfType<NclFindReplace>().ToArray();
                if (ops.Length == 0)
                {
                    continue;
                }

                bCheats++;
                bOps += ops.Length;
                bFiles.Add(entry.FullName);
                foreach (var op in ops)
                {
                    var physical = op.Line - 1;
                    if (physical < 0 || physical >= lines.Length || !lines[physical].Trim().StartsWith(op.Raw, StringComparison.Ordinal))
                    {
                        rawMismatch++;
                    }

                    var decoded = NclFindReplaceReference.Decode(op);
                    opDefects[decoded.Defect] = opDefects.GetValueOrDefault(decoded.Defect) + 1;
                    if (decoded.IsOk)
                    {
                        var bucket = (ulong)Math.Max(decoded.Definition!.Start, decoded.Definition.Stop);
                        windowEnds[bucket] = windowEnds.GetValueOrDefault(bucket) + 1;
                    }
                }

                if (NclStaticLowerer.Lower(cheat).IsOk)
                {
                    lowered++;
                }

                var status = verified.Items[index].Status;
                var result = NclFindReplaceQualifier.Qualify(cheat, status, lines);
                Assert(result.Status != NclFindReplaceStatus.ProvenStaticEquivalence && result.StaticWrites.Count == 0,
                    "Without image evidence no find/replace cheat may be proven.");
                withSource[result.Status] = withSource.GetValueOrDefault(result.Status) + 1;
                if (ops.Any(op => op.Original.SequenceEqual(op.Replacement)))
                {
                    var key = $"{result.Status}/{string.Join("+", result.Reasons)}";
                    identical[key] = identical.GetValueOrDefault(key) + 1;
                }
                defects[result.Defect] = defects.GetValueOrDefault(result.Defect) + 1;
                foreach (var reason in result.Reasons)
                {
                    reasons[reason] = reasons.GetValueOrDefault(reason) + 1;
                }

                if (result.Status == NclFindReplaceStatus.EvidenceRequired)
                {
                    evidence[result.EvidenceRequired] = evidence.GetValueOrDefault(result.EvidenceRequired) + 1;
                    var onlyImage = result.Reasons.SequenceEqual([NclFindReplaceReason.ImageUnavailable]);
                    if (onlyImage && standard is null)
                    {
                        standard = (cheat, status, lines);
                    }
                }

                // D7-L: the normalized-text fidelity may only move a strictly
                // Ambiguous cheat to EvidenceRequired with an explicit hazard,
                // or to a status that is never convertible (it may reveal that
                // a long line has no effect, or that it is order dependent).
                var lenient = NclFindReplaceQualifier.Qualify(cheat, status, lines, fidelity: NclFindReplaceFidelity.NormalizedText);
                normalized[lenient.Status] = normalized.GetValueOrDefault(lenient.Status) + 1;
                var hazard = lenient.Reasons.Contains(NclFindReplaceReason.LegacyRuntimeHazard);
                hazards += hazard ? 1 : 0;
                Assert(lenient.Status != NclFindReplaceStatus.ProvenStaticEquivalence && lenient.StaticWrites.Count == 0,
                    "The normalized fidelity must never prove a find/replace cheat.");
                Assert(lenient.Status == result.Status ||
                       (result.Status == NclFindReplaceStatus.Ambiguous && lenient.Status == NclFindReplaceStatus.EvidenceRequired && hazard) ||
                       (result.Status == NclFindReplaceStatus.Ambiguous && lenient.Status < NclFindReplaceStatus.Ambiguous && !hazard),
                    $"Normalized fidelity may only lift Ambiguous to EvidenceRequired with a hazard; got {result.Status} -> {lenient.Status}.");
                Assert(!hazard || (lenient.EvidenceRequired & NclFindReplaceEvidence.LegacyRuntimeConfirmation) != 0,
                    "A legacy-runtime hazard must require confirmation that no evidence can supply.");

                var blind = NclFindReplaceQualifier.Qualify(cheat, status);
                withoutSource[blind.Status] = withoutSource.GetValueOrDefault(blind.Status) + 1;
                Assert(blind.Status != NclFindReplaceStatus.EvidenceRequired ||
                       (blind.EvidenceRequired & NclFindReplaceEvidence.SourceText) != 0,
                    "Without source text an evidence-required cheat must ask for it.");
            }
        }

        Assert(bCheats == 8635 && bOps == 11193 && bFiles.Count == 1333,
            $"Corpus B totals changed: {bCheats} cheats, {bOps} ops, {bFiles.Count} files.");
        Assert(lowered == 0, "Production static lowering must still reject every find/replace cheat.");
        Assert(withSource.Values.Sum() == bCheats && withoutSource.Values.Sum() == bCheats,
            "Every B cheat gets exactly one status.");

        // Pinned corpus measurement (ncl.zip C4C70C6E...8B8, Artemis 183ba3cb
        // semantics). A change here must be explained, not re-pinned blindly.
        // D8 (physical line numbers) moved one cheat, Mass Effect 2 "AoB Max
        // And Infinite Ammo On Reload", from a false SourceTextDivergence
        // (2188/6431, 43 divergences, 1 raw mismatch) to EvidenceRequired.
        Assert(withSource.GetValueOrDefault(NclFindReplaceStatus.Invalid) == 16 &&
               withSource.GetValueOrDefault(NclFindReplaceStatus.Unsupported) == 0 &&
               withSource.GetValueOrDefault(NclFindReplaceStatus.RuntimeDependent) == 0 &&
               withSource.GetValueOrDefault(NclFindReplaceStatus.Ambiguous) == 2187 &&
               withSource.GetValueOrDefault(NclFindReplaceStatus.EvidenceRequired) == 6432,
            "Pinned B status split changed (16/0/0/2187/6432/0).");
        Assert(normalized.GetValueOrDefault(NclFindReplaceStatus.Invalid) == 16 &&
               normalized.GetValueOrDefault(NclFindReplaceStatus.Unsupported) == 3 &&
               normalized.GetValueOrDefault(NclFindReplaceStatus.RuntimeDependent) == 0 &&
               normalized.GetValueOrDefault(NclFindReplaceStatus.Ambiguous) == 80 &&
               normalized.GetValueOrDefault(NclFindReplaceStatus.EvidenceRequired) == 8536 &&
               normalized.GetValueOrDefault(NclFindReplaceStatus.ProvenStaticEquivalence) == 0 &&
               hazards == 2104,
            "Pinned normalized-text split changed (16/3/0/80/8536/0, 2104 hazards). Of the 2,110 overflow-only cheats, 2,104 move to EvidenceRequired, 3 decode to no effect and 3 are order dependent.");
        Assert(withoutSource.GetValueOrDefault(NclFindReplaceStatus.Ambiguous) == 2163 &&
               withoutSource.GetValueOrDefault(NclFindReplaceStatus.EvidenceRequired) == 6456,
            "Pinned B split without source text changed (2163/6456).");
        Assert(reasons.GetValueOrDefault(NclFindReplaceReason.DefinitionUndefined) == 2161 &&
               reasons.GetValueOrDefault(NclFindReplaceReason.SourceTextDivergence) == 42 &&
               reasons.GetValueOrDefault(NclFindReplaceReason.OrderDependentStaticWrite) == 2 &&
               opDefects.GetValueOrDefault(NclFindReplaceDefect.LineBufferOverflow) == 2731 &&
               opDefects.GetValueOrDefault(NclFindReplaceDefect.AddressTokenLength) == 17 &&
               opDefects.GetValueOrDefault(NclFindReplaceDefect.PatternLengthMismatch) == 2 &&
               opDefects.GetValueOrDefault(NclFindReplaceDefect.None) == 8443 &&
               rawMismatch == 0,
            "Pinned B reasons or per-op defects changed.");
        Assert(windowEnds.Count == 1 && windowEnds.GetValueOrDefault(0x04000000UL) == 8443,
            "Every well-formed B op scans up to 0x04000000: proof would need 64 MiB of immutable code.");

        var report = Report(cheats, bCheats, bOps, bFiles.Count, rawMismatch, withSource, withoutSource, normalized, reasons, defects, opDefects, evidence, windowEnds) +
            $"Normalized-text fidelity: {hazards} cheats carry LegacyRuntimeHazard; none can be proven.{Environment.NewLine}{Environment.NewLine}" +
            "Cheats with a parsed B op whose replacement equals the original (status/reasons): " +
            string.Join("; ", identical.Select(pair => $"{pair.Key} = {pair.Value}")) + Environment.NewLine + Environment.NewLine;
        var path = Environment.GetEnvironmentVariable("R3_NCL_FINDREPLACE_OUT");
        Console.WriteLine(report);
        if (!string.IsNullOrWhiteSpace(path))
        {
            File.WriteAllText(path, report);
        }

        var demo = Demonstrate(standard);
        Console.WriteLine(demo);
        if (!string.IsNullOrWhiteSpace(path))
        {
            File.AppendAllText(path, demo);
        }
    }

    // A corpus cheat on a synthetic image shaped like a real main executable
    // (code, then data, then unmapped): its 64 MiB window reads data memory,
    // so it stays runtime-dependent. Synthetic: this shows what segment
    // evidence decides, not the layout of any real title.
    private static string Demonstrate((NclCheat Cheat, NclVerifyStat Status, string[] Lines)? standard)
    {
        Assert(standard is not null, "The corpus must contain an evidence-required cheat.");
        var builder = new StringBuilder();
        var (cheat, status, lines) = standard!.Value;
        var definitions = cheat.Operations.OfType<NclFindReplace>().Select(op => NclFindReplaceReference.Decode(op).Definition!).ToArray();
        var low = definitions.Min(definition => Math.Min(definition.Start, definition.Stop));
        var mixed = NclGuestImage.Create(
        [
            new NclGuestRegion(low, new byte[0x100000], NclGuestRegionClass.ImmutableCode),
            new NclGuestRegion(low + 0x100000, new byte[0x100000], NclGuestRegionClass.StableMutable)
        ]);
        var runtime = NclFindReplaceQualifier.Qualify(cheat, status, lines, mixed);
        Assert(runtime.Status == NclFindReplaceStatus.RuntimeDependent &&
               runtime.Reasons.Contains(NclFindReplaceReason.WindowReadsMutableMemory),
            $"A window over data memory must stay runtime-dependent; got {runtime.Status}.");
        builder.AppendLine(CultureInfo.InvariantCulture,
            $"- Standard-window demo ({cheat.Name}): {runtime.Status} [{string.Join(", ", runtime.Reasons)}].");
        return builder.ToString();
    }

    private static string Report(
        int cheats,
        int bCheats,
        int bOps,
        int bFiles,
        int rawMismatch,
        Dictionary<NclFindReplaceStatus, int> withSource,
        Dictionary<NclFindReplaceStatus, int> withoutSource,
        Dictionary<NclFindReplaceStatus, int> normalized,
        Dictionary<NclFindReplaceReason, int> reasons,
        Dictionary<NclFindReplaceDefect, int> defects,
        Dictionary<NclFindReplaceDefect, int> opDefects,
        Dictionary<NclFindReplaceEvidence, int> evidence,
        Dictionary<ulong, int> windowEnds)
    {
        var builder = new StringBuilder();
        builder.AppendLine(CultureInfo.InvariantCulture,
            $"NclFindReplace coverage: cheats {cheats}; B cheats {bCheats}; B ops {bOps}; B files {bFiles}; raw/source mismatches {rawMismatch}.");
        builder.AppendLine("| Status | Strict PRX, with source text | Strict PRX, without source text | Normalized text (D7-L), with source text |");
        builder.AppendLine("|---|---|---|---|");
        foreach (var value in Enum.GetValues<NclFindReplaceStatus>())
        {
            builder.AppendLine(CultureInfo.InvariantCulture,
                $"| {value} | {withSource.GetValueOrDefault(value)} | {withoutSource.GetValueOrDefault(value)} | {normalized.GetValueOrDefault(value)} |");
        }

        Table(builder, "Reason (cheats, with source text)", reasons);
        Table(builder, "First defect per cheat", defects);
        Table(builder, "Defect per B op", opDefects);
        Table(builder, "Evidence still required (cheats)", evidence);
        builder.AppendLine();
        builder.AppendLine("| Higher range address (well-formed ops) | Ops |");
        builder.AppendLine("|---|---|");
        foreach (var pair in windowEnds.OrderBy(pair => pair.Key))
        {
            builder.AppendLine(CultureInfo.InvariantCulture, $"| 0x{pair.Key:X8} | {pair.Value} |");
        }

        builder.AppendLine();
        return builder.ToString();
    }

    private static void Table<TKey>(StringBuilder builder, string title, Dictionary<TKey, int> values)
        where TKey : struct, Enum
    {
        builder.AppendLine();
        builder.AppendLine(CultureInfo.InvariantCulture, $"| {title} | Count |");
        builder.AppendLine("|---|---|");
        foreach (var pair in values.OrderBy(pair => pair.Key))
        {
            builder.AppendLine(CultureInfo.InvariantCulture, $"| {pair.Key} | {pair.Value} |");
        }
    }

    // Same line normalisation as NclParser.ReadText, so op.Line indexes it.
    private static string Normalize(string text) =>
        text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').TrimStart('\uFEFF');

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
