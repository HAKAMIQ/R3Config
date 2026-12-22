using System.Globalization;
using System.Text.RegularExpressions;
using R3Config.Mdl;
using YamlDotNet.RepresentationModel;

namespace R3Config.Svc.Discovery;

public sealed record PpuReferencePatch(string Name, IReadOnlyList<PpuPatchWord> Words);

public enum PpuReferenceOutcome
{
    Top1,
    Top5,
    Lower,
    Missing,
    NotStoreBased
}

// One reference case: the store a library cheat changes (directly, or the
// store right after the arithmetic it changes), and where the ranker put it
// when it was given only the slot. Claimed: the ranker said Leading.
public sealed record PpuReferenceCase(
    string Patch,
    uint Truth,
    PpuReferenceOutcome Outcome,
    int Rank,
    int Matched,
    bool Claimed,
    bool ClaimWrong,
    string Note);

public sealed record PpuReferenceReport(IReadOnlyList<PpuReferenceCase> Cases)
{
    public int Measured => Cases.Count(item => item.Outcome != PpuReferenceOutcome.NotStoreBased);

    public int InTopFive => Cases.Count(item => item.Outcome is PpuReferenceOutcome.Top1 or PpuReferenceOutcome.Top5);

    public int WrongClaims => Cases.Count(item => item.ClaimWrong);
}

// R3-C measured on cheats that already exist: the answer (the patched word) is
// hidden from the ranker, which receives only what a discovery would give it:
// the width, kind and offset of the value and the direction a player saw.
public static partial class PpuReferenceCheck
{
    private const int Follow = 8;

    // be32 writes of every patch of one PPU hash in an RPCS3 patch file.
    public static IReadOnlyList<PpuReferencePatch> Load(string yaml, string ppuHash)
    {
        ArgumentNullException.ThrowIfNull(yaml);
        ArgumentNullException.ThrowIfNull(ppuHash);
        var stream = R3Bound.LoadYaml(yaml, "Reference patches");
        var patches = new List<PpuReferencePatch>();
        if (stream.Documents.Count == 0 || stream.Documents[0].RootNode is not YamlMappingNode root)
        {
            return patches;
        }

        foreach (var (key, value) in root.Children)
        {
            if (key is not YamlScalarNode { Value: { } name } ||
                !name.StartsWith("PPU-" + ppuHash, StringComparison.OrdinalIgnoreCase) || value is not YamlMappingNode titles)
            {
                continue;
            }

            foreach (var (title, body) in titles.Children)
            {
                if (title is not YamlScalarNode { Value: { } patchName } || body is not YamlMappingNode fields ||
                    !fields.Children.TryGetValue(new YamlScalarNode("Patch"), out var lines) || lines is not YamlSequenceNode list)
                {
                    continue;
                }

                var words = new List<PpuPatchWord>();
                Collect(list, words);
                if (words.Count > 0)
                {
                    patches.Add(new PpuReferencePatch(patchName, words));
                }
            }
        }

        return patches;
    }

    // be32 lines, also inside "load" groups and anchors' nested lists.
    private static void Collect(YamlSequenceNode node, List<PpuPatchWord> words)
    {
        if (node.Children.Count == 3 && node.Children[0] is YamlScalarNode { Value: "be32" })
        {
            if (Number(node.Children[1]) is { } address && Number(node.Children[2]) is { } value)
            {
                words.Add(new PpuPatchWord(address, 0, value));
            }

            return;
        }

        foreach (var child in node.Children.OfType<YamlSequenceNode>())
        {
            Collect(child, words);
        }
    }

    public static PpuReferenceReport Evaluate(PpuCodeImage image, IEnumerable<PpuReferencePatch> patches)
    {
        ArgumentNullException.ThrowIfNull(image);
        ArgumentNullException.ThrowIfNull(patches);
        var cases = new List<PpuReferenceCase>();
        foreach (var patch in patches)
        {
            var observed = DecreasePattern().IsMatch(patch.Name) ? PpuValueChange.Decrease : PpuValueChange.Unknown;
            var truths = new HashSet<uint>();
            var notes = new List<string>();
            // A code cave is reached by a branch put over an original
            // instruction; the cave's own words replace code that is unused.
            var hooks = patch.Words.Where(word => word.Replacement >> 26 == 18 && (word.Replacement & 1) == 0).ToArray();
            foreach (var word in hooks.Length > 0 ? hooks : patch.Words)
            {
                if (Truth(image, word.Address) is { } truth)
                {
                    truths.Add(truth);
                }
                else
                {
                    notes.Add(string.Create(CultureInfo.InvariantCulture, $"0x{word.Address:X8}"));
                }
            }

            if (truths.Count == 0)
            {
                cases.Add(new PpuReferenceCase(patch.Name, 0, PpuReferenceOutcome.NotStoreBased, 0, 0, false, false,
                    "no store at or after " + string.Join(",", notes.Take(4))));
                continue;
            }

            foreach (var truth in truths.Order())
            {
                image.TryWord(truth, out var stored);
                var access = PpuDataFlow.Decode(truth, stored).Access;
                var target = new PpuStoreTarget(access.AccessWidth, access.FloatingPoint, access.Displacement, null, observed);
                var ranking = PpuStoreAnalysis.Rank(image, target, int.MaxValue);
                var rank = ranking.Candidates.ToList().FindIndex(candidate => candidate.Address == truth) + 1;
                var outcome = rank == 1 ? PpuReferenceOutcome.Top1 : rank is >= 2 and <= 5 ? PpuReferenceOutcome.Top5
                    : rank > 5 ? PpuReferenceOutcome.Lower : PpuReferenceOutcome.Missing;
                var claimed = ranking.Verdict == PpuRankingVerdict.Leading;
                cases.Add(new PpuReferenceCase(patch.Name, truth, outcome, rank, ranking.Matched, claimed, claimed && rank != 1,
                    string.Create(CultureInfo.InvariantCulture, $"width {access.AccessWidth} offset 0x{access.Displacement:X} {ranking.Verdict}")));
            }
        }

        return new PpuReferenceReport(cases);
    }

    // The store the patch changes: the word itself when it is a store, else
    // the first store of the value it computes, inside the same straight code.
    private static uint? Truth(PpuCodeImage image, uint address)
    {
        if (!image.TryWord(address, out var word))
        {
            return null;
        }

        var op = PpuDataFlow.Decode(address, word);
        if (Usable(op))
        {
            return address;
        }

        if (op.Destination.IsNone || op.Kind is PpuOperationKind.Load or PpuOperationKind.Opaque or PpuOperationKind.Call)
        {
            return null;
        }

        for (var step = 1; step <= Follow; step++)
        {
            var at = address + (uint)(step * 4);
            if (!image.TryWord(at, out var next))
            {
                return null;
            }

            var later = PpuDataFlow.Decode(at, next);
            if (later.Kind == PpuOperationKind.Store && later.First == op.Destination)
            {
                return Usable(later) ? at : null;
            }

            if (later.EndsBlock || later.Kind is PpuOperationKind.Call or PpuOperationKind.ConditionalBranch || later.Writes(op.Destination))
            {
                return null;
            }
        }

        return null;
    }

    private static bool Usable(PpuOperation op) =>
        op.Kind == PpuOperationKind.Store && op.Access.IndexRegister < 0 && op.Access.BaseRegister is not (0 or 1);

    private static uint? Number(YamlNode node) =>
        node is YamlScalarNode { Value: { } text } &&
        (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            ? uint.TryParse(text.AsSpan(2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var hex) ? hex : (uint?)null
            : uint.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var plain) ? plain : null) is { } value
            ? value
            : null;

    // What a player would have seen the value do before wanting such a cheat.
    [GeneratedRegex(@"(?i)infinite|never decrease|does ?n[o']t decrease|not decrease|freeze|no reload|always full|unlimited|no damage|invincib")]
    private static partial Regex DecreasePattern();
}
