using System.Globalization;
using FsCheck;
using FsCheck.Fluent;
using Microsoft.FSharp.Core;
using R3Config.Mdl;
using R3Config.Svc;

namespace R3Config.Tests;

// Opcode B reference model (NclFindReplaceReference) and its qualifier,
// checked against hand-derived PRX vectors (Artemis 183ba3cb main.c), an
// independent position-driven oracle, a classical greedy oracle and negative
// controls. Synthetic bytes only; nothing touches RPCS3 or a process.
// R3_FSCHECK_SEED=<ulong>|random replays or explores like NclParserPropertyT.
internal static class NclFindReplaceReferenceT
{
    private const ulong DefaultSeed = 20261216UL;
    private const int MaxTest = 300;
    private const uint Code = 0x10000;

    public static void Run()
    {
        Decoding();
        Golden();
        Qualification();
        NormalizedFidelity();
        NegativeControls();
        ReplayBudgetAndCancellation();
        Properties();
        Console.WriteLine("NclFindReplace reference model: decode, golden scan, qualification, negative controls and properties PASS.");
    }

    // ---- decode (ParseLine text rules) --------------------------------------

    private static void Decoding()
    {
        var ok = NclFindReplaceReference.Decode("B 00010000 04000000", "B 11223344 55667788");
        Assert(ok.IsOk && ok.Definition!.Start == 0x10000 && ok.Definition.Stop == 0x04000000 &&
               ok.Definition.CountLimit == 0 &&
               ok.Definition.Original.SequenceEqual(new byte[] { 0x11, 0x22, 0x33, 0x44 }) &&
               ok.Definition.Replacement.SequenceEqual(new byte[] { 0x55, 0x66, 0x77, 0x88 }),
            "A canonical B pair decodes to its start, end, count 0 and byte patterns.");

        Assert(Count("B2") == 2 && Count("BA") == 10 && Count("B7FFFFFFF") == int.MaxValue,
            "The B count is the hexadecimal rest of the command.");
        Assert(Count("B80000000") == 0,
            "A count that reads as a negative int becomes 0 (no limit), main.c:540-541.");
        Defect("B123456789 00010000 04000000", "B 11223344 55667788", NclFindReplaceDefect.CountTokenLength,
            "A count of 9 digits overflows the 4-byte address buffer.");
        Defect("b 00010000 04000000", "B 11223344 55667788", NclFindReplaceDefect.LowercaseOpcode,
            "The PRX dispatches only an upper-case B.");
        Defect("B 0010000 04000000", "B 11223344 55667788", NclFindReplaceDefect.AddressTokenLength,
            "Start must be exactly 8 digits.");
        Defect("B 00010000 4000000", "B 11223344 55667788", NclFindReplaceDefect.AddressTokenLength,
            "End must be exactly 8 digits.");
        Defect("B  00010000 04000000", "B 11223344 55667788", NclFindReplaceDefect.LineShape,
            "Two spaces in a row fail isCodeLineValid.");
        Defect("B 00010000 04000000", "B 11223344 55667788 00", NclFindReplaceDefect.LineShape,
            "A second line with four tokens fails isCodeLineValid.");
        Defect("B 00010000 04000000", null, NclFindReplaceDefect.MissingSecondLine,
            "B without a second line has no pattern.");
        Defect("B 00010000 04000000", "B 1122334 5566778", NclFindReplaceDefect.OddPatternLength,
            "Odd hex patterns are rejected.");
        Defect("B 00010000 04000000", "B 11223344 5566778899", NclFindReplaceDefect.PatternLengthMismatch,
            "Different pattern lengths overflow the swapped PRX buffers.");
        Defect("B 00010000 04000000", "B 112233 445566", NclFindReplaceDefect.PatternTooShort,
            "Patterns under 4 bytes are written outside their buffer.");

        var longest = "B " + new string('1', 48) + " " + new string('2', 48);
        var tooLong = "B " + new string('1', 50) + " " + new string('2', 50);
        Assert(longest.Length == 99 && NclFindReplaceReference.Decode("B 00010000 04000000", longest).IsOk,
            "A 99-character line still fits lineBuf[100] with its NUL.");
        Defect("B 00010000 04000000", tooLong, NclFindReplaceDefect.LineBufferOverflow,
            "A 103-character line overflows lineBuf[100].");

        // main.c:220 converts c < 'A' ? c - '0' : c - '7' without case folding:
        // 'a' becomes 0x2A, harmless as a high nibble, wrong as a low nibble.
        var quirk = NclFindReplaceReference.Decode("B 00010000 04000000", "B 0a223344 0a223344");
        Assert(quirk.Defect == NclFindReplaceDefect.CaseQuirkChangesBytes &&
               quirk.Definition!.Original[0] == 0x2A,
            "A lower-case low nibble makes the PRX search 0x2A instead of 0x0A.");
        var sameBytes = NclFindReplaceReference.Decode("B 00010000 04000000", "B aabbaabb 11111111");
        Assert(sameBytes.IsOk && sameBytes.Definition!.Original.SequenceEqual(new byte[] { 0xAA, 0xBB, 0xAA, 0xBB }),
            "'aa' and 'bb' happen to convert to the same bytes, so they are not a defect.");
        Defect("B 00010000 04000000", "B ccddccdd 11111111", NclFindReplaceDefect.CaseQuirkChangesBytes,
            "'cc' converts to 0xEC in the PRX.");
        Defect("B 0001000a 04000000", "B 11223344 55667788", NclFindReplaceDefect.CaseQuirkChangesBytes,
            "A lower-case address digit changes the PRX address.");
    }

    private static int Count(string command) =>
        NclFindReplaceReference.Decode(command + " 00010000 04000000", "B 11223344 55667788").Definition!.CountLimit;

    private static void Defect(string first, string? second, NclFindReplaceDefect expected, string message)
    {
        var result = NclFindReplaceReference.Decode(first, second);
        Assert(!result.IsOk && result.Defect == expected, $"{message} Expected {expected}, got {result.Defect}.");
    }

    // ---- golden scans (main.c:704-755) --------------------------------------

    private static readonly byte[] O = [1, 2, 3, 4];
    private static readonly byte[] R = [9, 8, 7, 6];

    private static void Golden()
    {
        var image = CodeImage(0x3000, (0x40, O));
        var trace = NclFindReplaceReference.Run(Def(Code, Code + 0x100, 0, O, R), image);
        Assert(Writes(trace) == "10040" && Read(image, Code + 0x40, 4).SequenceEqual(R),
            "One match is replaced in place.");

        image = CodeImage(0x3000, (0x10, O), (0x20, O), (0x30, O));
        trace = NclFindReplaceReference.Run(Def(Code, Code + 0x100, 0, O, R), image);
        Assert(Writes(trace) == "10010,10020,10030", "Count 0 replaces every match in ascending order.");

        image = CodeImage(0x3000, (0x10, O), (0x20, O), (0x30, O));
        trace = NclFindReplaceReference.Run(Def(Code, Code + 0x100, 2, O, R), image);
        Assert(Writes(trace) == "10010,10020", "Count 2 stops after two matches.");

        image = CodeImage(0x3000, (0x23, O));
        trace = NclFindReplaceReference.Run(Def(Code, Code + 0x24, 0, O, R), image);
        Assert(Writes(trace) == "10023", "A match must only start before the end; it may run past it.");
        image = CodeImage(0x3000, (0x24, O));
        trace = NclFindReplaceReference.Run(Def(Code, Code + 0x24, 0, O, R), image);
        Assert(trace.Matches.Count == 0, "A match starting at the end address is outside the range.");

        image = CodeImage(0x3000, (0x10, O), (0x20, O));
        trace = NclFindReplaceReference.Run(Def(Code + 0x100, Code, 0, O, R), image);
        Assert(Writes(trace) == "10010,10020", "A reversed range with count 0 scans the swapped range.");
        image = CodeImage(0x3000, (0x10, O), (0x20, O));
        trace = NclFindReplaceReference.Run(Def(Code + 0x100, Code, 1, O, R), image);
        Assert(trace.Matches.Count == 0 && trace.ChunksRead == 1,
            "A reversed range with a count writes nothing: the counter starts at the swapped address (main.c:722-736).");

        // The counter starts at the swapped start (3): count 5 leaves 2 matches.
        image = Image(new NclGuestRegion(0, Pattern(0x2000, (1, new byte[] { 7 }), (2, new byte[] { 7 })), NclGuestRegionClass.ImmutableCode));
        trace = NclFindReplaceReference.Run(Def(3, 0, 5, [7], [8]), image);
        Assert(Writes(trace) == "1,2",
            "A reversed range whose start is below the count still writes count - start matches.");

        var aa = new byte[] { 0xAA, 0xAA, 0xAA, 0xAA };
        var bb = new byte[] { 0xBB, 0xBB, 0xBB, 0xBB };
        image = CodeImage(0x3000, (0x100, new byte[] { 0xAA, 0xAA, 0xAA, 0xAA, 0xAA, 0xAA, 0xAA, 0xAA, 0xAA, 0xAA }));
        trace = NclFindReplaceReference.Run(Def(Code, Code + 0x200, 0, aa, bb), image);
        Assert(Writes(trace) == "10100,10104", "Self-overlapping matches are taken left to right without overlap.");

        // Chunk k covers starts [Code + k*S, Code + (k+1)*S), S = 0x1000 - 4.
        // A match at the last start of chunk 0 is followed by chunk 1, which
        // re-reads live memory: the skip of binc - 1 does not carry over.
        var shift = new byte[] { 9, 1, 2, 3 };
        image = CodeImage(0x3000, (0xFFB, new byte[] { 1, 2, 3, 4, 4 }));
        trace = NclFindReplaceReference.Run(Def(Code, Code + 0x1800, 0, O, shift), image);
        Assert(Writes(trace) == "10FFB,10FFC",
            "At a chunk boundary the replaced bytes are scanned again and match a second time.");
        image = CodeImage(0x3000, (0x100, new byte[] { 1, 2, 3, 4, 4 }));
        trace = NclFindReplaceReference.Run(Def(Code, Code + 0x1800, 0, O, shift), image);
        Assert(Writes(trace) == "10100", "Inside a chunk the skip prevents the second match.");

        // The chunk at Code + 0xFFC reads up to Code + 0x1FFC, past the mapped
        // 0x1800 bytes: the whole chunk is skipped, so its match is missed.
        image = CodeImage(0x1800, (0xFFE, O));
        trace = NclFindReplaceReference.Run(Def(Code, Code + 0x1000, 0, O, R), image);
        Assert(trace.Matches.Count == 0 && trace.ChunksSkipped == 1,
            "A chunk that runs into unmapped memory is skipped entirely (main.c:727).");
        image = CodeImage(0x1800, (0xFFE, O));
        trace = NclFindReplaceReference.Run(Def(Code, Code + 0x1000, 0, O, R), image, NclChunkReadPolicy.ReadUncertain);
        Assert(Writes(trace) == "10FFE", "With a partial read allowed the same match would be found.");

        image = Image(new NclGuestRegion(0, Pattern(0x2000, (0, O), (0x10, O)), NclGuestRegionClass.ImmutableCode));
        trace = NclFindReplaceReference.Run(Def(0, 0x100, 1, O, R), image);
        Assert(trace.Matches.Count == 1 && !trace.Matches[0].Written && trace.Writes.Count == 0 &&
               Read(image, 0, 4).SequenceEqual(O),
            "A match at address 0 counts but is not written (WriteMem skips address 0).");
        trace = NclFindReplaceReference.Run(Def(0, 0x100, 2, O, R), Image(new NclGuestRegion(0, Pattern(0x2000, (0, O), (0x10, O)), NclGuestRegionClass.ImmutableCode)));
        Assert(Writes(trace) == "10", "The address-0 match still uses one unit of the count.");

        image = Image(new NclGuestRegion(0xFFFFE000, Pattern(0x2000, (0x10, O), (0x1FFA, O)), NclGuestRegionClass.ImmutableCode));
        trace = NclFindReplaceReference.Run(Def(0xFFFFE000, 0xFFFFFFFF, 0, O, R), image);
        Assert(Writes(trace) == "FFFFE010" && trace.ChunksSkipped == 1,
            "At the top of the address space the last chunk would cross 2^32 and is skipped without overflow.");

        image = CodeImage(0x3000);
        trace = NclFindReplaceReference.Run(Def(Code, Code + 0x100, 0, O, R), image);
        Assert(trace.Matches.Count == 0 && trace.Writes.Count == 0, "No match changes nothing.");
        trace = NclFindReplaceReference.Run(Def(Code, Code, 0, O, R), image);
        Assert(trace.ChunksRead == 0 && trace.ChunksSkipped == 0, "An empty range reads nothing.");

        var first = CodeImage(0x3000, (0x10, O), (0xFFB, new byte[] { 1, 2, 3, 4, 4 }));
        var second = first.Clone();
        Assert(Same(NclFindReplaceReference.Run(Def(Code, Code + 0x1800, 0, O, shift), first),
                    NclFindReplaceReference.Run(Def(Code, Code + 0x1800, 0, O, shift), second)) &&
               Read(first, Code, 0x3000).SequenceEqual(Read(second, Code, 0x3000)),
            "The same definition on the same image gives the same trace and bytes.");

        MustThrow(() => NclFindReplaceReference.Run(Def(Code, Code + 1, 0, [], R), CodeImage(0x3000)),
            "An empty pattern is undefined in the PRX and must be refused.");
        MustThrow(() => NclFindReplaceReference.Run(Def(Code, Code + 1, 0, new byte[0x1000], R), CodeImage(0x3000)),
            "A pattern of a whole chunk never advances the scan and must be refused.");
    }

    // ---- qualification -------------------------------------------------------

    private static void Qualification()
    {
        const string window = "B 00010000 00010100";
        var (cheat, status, lines) = Parse(window, "B 01020304 09080706");
        var noImage = NclFindReplaceQualifier.Qualify(cheat, status, lines);
        Assert(noImage.Status == NclFindReplaceStatus.EvidenceRequired &&
               noImage.EvidenceRequired == (NclFindReplaceEvidence.ExecutableImage | NclFindReplaceEvidence.SegmentClasses | NclFindReplaceEvidence.PostApplyReadback) &&
               noImage.Reasons.SequenceEqual([NclFindReplaceReason.ImageUnavailable]),
            "Without an image a well-formed B cheat needs image, segment classes and readback.");
        var noSource = NclFindReplaceQualifier.Qualify(cheat, status);
        Assert(noSource.Status == NclFindReplaceStatus.EvidenceRequired &&
               (noSource.EvidenceRequired & NclFindReplaceEvidence.SourceText) != 0,
            "Without the source lines the PRX text cannot be confirmed.");

        var proven = NclFindReplaceQualifier.Qualify(cheat, status, lines, CodeImage(0x3000, (0x40, O)));
        Assert(proven.Status == NclFindReplaceStatus.ProvenStaticEquivalence &&
               proven.StaticWrites.Count == 1 && proven.StaticWrites[0].Address == Code + 0x40 &&
               proven.StaticWrites[0].Bytes.SequenceEqual(R) &&
               proven.EvidenceRequired == NclFindReplaceEvidence.PostApplyReadback,
            "A window inside immutable code with one match is proven; the static write is the replacement.");
        Assert(!NclStaticLowerer.Lower(cheat).IsOk,
            "Production static lowering still refuses find/replace (eligibility unchanged).");

        var mutable = Image(
            new NclGuestRegion(Code, Pattern(0x80, (0x40, O)), NclGuestRegionClass.ImmutableCode),
            new NclGuestRegion(Code + 0x80, new byte[0x2F80], NclGuestRegionClass.StableMutable));
        Expect(NclFindReplaceQualifier.Qualify(cheat, status, lines, mutable),
            NclFindReplaceStatus.RuntimeDependent, NclFindReplaceReason.WindowReadsMutableMemory,
            "A window that reads data memory depends on when Artemis is activated.");

        var (wide, wideStatus, wideLines) = Parse("B 00010000 00014000", "B 01020304 09080706");
        Expect(NclFindReplaceQualifier.Qualify(wide, wideStatus, wideLines, CodeImage(0x3000, (0x40, O))),
            NclFindReplaceStatus.RuntimeDependent, NclFindReplaceReason.WindowReadsVolatileMemory,
            "A window that reaches unmapped memory depends on later mappings.");

        Expect(NclFindReplaceQualifier.Qualify(cheat, status, lines, CodeImage(0x3000)),
            NclFindReplaceStatus.Ambiguous, NclFindReplaceReason.NoMatch,
            "No match in the image is not a conversion (wrong version or already patched).");

        var (edge, edgeStatus, edgeLines) = Parse("B 00010000 00011000", "B 01020304 09080706");
        Expect(NclFindReplaceQualifier.Qualify(edge, edgeStatus, edgeLines, CodeImage(0x1800, (0xFFE, O))),
            NclFindReplaceStatus.Ambiguous, NclFindReplaceReason.ChunkOutcomeDependsOnMapping,
            "A match in a chunk that crosses the mapped end depends on the PS3 read semantics.");

        var (constant, constantStatus, constantLines) = ParseState(window, "B 01020304 09080706", "1");
        Expect(NclFindReplaceQualifier.Qualify(constant, constantStatus, constantLines, CodeImage(0x3000, (0x40, O))),
            NclFindReplaceStatus.RuntimeDependent, NclFindReplaceReason.ConstantWrite,
            "A constant-write cheat repeats the scan and is not a one-shot patch.");

        var (pointer, pointerStatus, pointerLines) = Parse("6 00020000 00000004", "0 00000000 01020304", window, "B 01020304 09080706");
        Expect(NclFindReplaceQualifier.Qualify(pointer, pointerStatus, pointerLines, CodeImage(0x3000, (0x40, O))),
            NclFindReplaceStatus.RuntimeDependent, NclFindReplaceReason.OtherRuntimeOperation,
            "A pointer operation in the same cheat stays runtime.");

        var (inside, insideStatus, insideLines) = Parse("0 00010050 11111111", window, "B 01020304 09080706");
        Expect(NclFindReplaceQualifier.Qualify(inside, insideStatus, insideLines, CodeImage(0x3000, (0x40, O))),
            NclFindReplaceStatus.Ambiguous, NclFindReplaceReason.OrderDependentStaticWrite,
            "A static write inside the B window makes the result order-dependent.");
        var (outside, outsideStatus, outsideLines) = Parse("0 00020000 11111111", window, "B 01020304 09080706");
        Assert(NclFindReplaceQualifier.Qualify(outside, outsideStatus, outsideLines, CodeImage(0x3000, (0x40, O))).Status ==
               NclFindReplaceStatus.ProvenStaticEquivalence,
            "A static write outside every B window keeps the cheat provable.");

        var gapText = Block(window, string.Empty, "B 01020304 09080706");
        var (gap, gapStatus) = ParseText(gapText);
        Expect(NclFindReplaceQualifier.Qualify(gap, gapStatus, SourceLines(gapText), CodeImage(0x3000, (0x40, O))),
            NclFindReplaceStatus.Ambiguous, NclFindReplaceReason.SourceTextDivergence,
            "An empty line between the B lines is read by the PRX as the pattern line.");

        var (same, sameStatus, sameLines) = Parse(window, "B 01020304 01020304");
        Expect(NclFindReplaceQualifier.Qualify(same, sameStatus, sameLines, CodeImage(0x3000, (0x40, O))),
            NclFindReplaceStatus.Unsupported, NclFindReplaceReason.NoEffect,
            "Replacing bytes with themselves has no effect to convert.");
        var (reversed, reversedStatus, reversedLines) = Parse("B1 00010100 00010000", "B 01020304 09080706");
        Expect(NclFindReplaceQualifier.Qualify(reversed, reversedStatus, reversedLines, CodeImage(0x3000, (0x40, O))),
            NclFindReplaceStatus.Unsupported, NclFindReplaceReason.NoEffect,
            "A reversed range with a count never writes in the PRX.");

        var (missing, missingStatus, missingLines) = Parse(window);
        Expect(NclFindReplaceQualifier.Qualify(missing, missingStatus, missingLines),
            NclFindReplaceStatus.Invalid, NclFindReplaceReason.ParserInvalid,
            "A B line without its pattern line is invalid.");

        var (mismatch, mismatchStatus, mismatchLines) = Parse(window, "B 01020304 0908070605");
        var undefined = NclFindReplaceQualifier.Qualify(mismatch, mismatchStatus, mismatchLines, CodeImage(0x3000, (0x40, O)));
        Assert(undefined.Status == NclFindReplaceStatus.Ambiguous &&
               undefined.Defect == NclFindReplaceDefect.PatternLengthMismatch &&
               undefined.Reasons.Contains(NclFindReplaceReason.DefinitionUndefined),
            "Unequal pattern lengths have no defined PRX meaning.");

        var (longLine, longStatus, longLines) = Parse(window, "B " + new string('1', 50) + " " + new string('2', 50));
        Assert(NclFindReplaceQualifier.Qualify(longLine, longStatus, longLines).Defect == NclFindReplaceDefect.LineBufferOverflow,
            "A pattern line of 100+ characters overflows the PRX line buffer.");

        var option = NclFindReplaceQualifier.Qualify(cheat, NclVerifyStat.OptionSelectionRequired, lines, CodeImage(0x3000, (0x40, O)));
        Assert(option.Status == NclFindReplaceStatus.EvidenceRequired &&
               option.Reasons.Contains(NclFindReplaceReason.OptionSelectionPending) &&
               (option.EvidenceRequired & NclFindReplaceEvidence.OptionSelection) != 0,
            "An unresolved option is evidence still required.");
    }

    private static void Expect(
        NclFindReplaceQualification result,
        NclFindReplaceStatus status,
        NclFindReplaceReason reason,
        string message) =>
        Assert(result.Status == status && result.Reasons.Contains(reason) && result.StaticWrites.Count == 0,
            $"{message} Got {result.Status} [{string.Join(",", result.Reasons)}].");

    // ---- negative controls ----------------------------------------------------

    private static void NegativeControls()
    {
        // A model that carries the skip across chunks is wrong at a boundary;
        // the oracle and the golden vector must both notice.
        var shift = new byte[] { 9, 1, 2, 3 };
        var definition = Def(Code, Code + 0x1800, 0, O, shift);
        var image = CodeImage(0x3000, (0xFFB, new byte[] { 1, 2, 3, 4, 4 }));
        var wrong = PositionOracle(definition, image.Clone(), carrySkip: true);
        var right = PositionOracle(definition, image.Clone(), carrySkip: false);
        Assert(string.Join(",", wrong.Select(m => m.Address.ToString("X", CultureInfo.InvariantCulture))) == "10FFB" &&
               string.Join(",", right.Select(m => m.Address.ToString("X", CultureInfo.InvariantCulture))) == "10FFB,10FFC",
            "Negative control: the skip-carrying variant differs from the PRX at a chunk boundary.");
        Assert(Greedy(definition, image).Count == 1,
            "Negative control: classical greedy search is not the PRX across chunks.");

        // An oracle that forgets the reversed-count quirk must disagree.
        var reversed = Def(Code + 0x100, Code, 1, O, R);
        var quirkImage = CodeImage(0x3000, (0x10, O));
        Assert(PositionOracle(reversed, quirkImage.Clone(), false).Count == 0 &&
               PositionOracle(reversed, quirkImage.Clone(), false, ignoreSwapCounter: true).Count == 1,
            "Negative control: ignoring the swap counter changes the reversed-count result.");

        // One mutable byte inside a proven window removes the proof.
        var (cheat, status, lines) = Parse("B 00010000 00010100", "B 01020304 09080706");
        var split = Image(
            new NclGuestRegion(Code, Pattern(0xFF, (0x40, O)), NclGuestRegionClass.ImmutableCode),
            new NclGuestRegion(Code + 0xFF, new byte[1], NclGuestRegionClass.StableMutable),
            new NclGuestRegion(Code + 0x100, new byte[0x2F00], NclGuestRegionClass.ImmutableCode));
        Assert(NclFindReplaceQualifier.Qualify(cheat, status, lines, split).Status == NclFindReplaceStatus.RuntimeDependent,
            "Negative control: one mutable byte in the window prevents the proof.");
    }

    // ---- properties ------------------------------------------------------------

    private sealed record Scenario(
        uint Base,
        int Length,
        int Seed,
        int HoleOffset,
        int HoleLength,
        int StartOffset,
        int StopOffset,
        int CountLimit,
        byte[] Original,
        byte[] Replacement)
    {
        public override string ToString() =>
            FormattableString.Invariant(
                $"Base={Base:X} Len={Length:X} Seed={Seed} Hole={HoleOffset:X}+{HoleLength:X} Start={StartOffset} Stop={StopOffset} Count={CountLimit} O={Convert.ToHexString(Original)} R={Convert.ToHexString(Replacement)}");
    }

    private static void Properties()
    {
        var seed = ResolveSeed();
        Console.WriteLine($"NclFindReplace properties: FsCheck seed={seed} (replay with R3_FSCHECK_SEED={seed}).");

        Property(seed, "differential: the PRX loop equals the position-driven oracle", Prop.ForAll(
            Arb.From(Scenarios()),
            scenario =>
            {
                var (definition, image) = Build(scenario);
                var oracleImage = image.Clone();
                var trace = NclFindReplaceReference.Run(definition, image);
                var oracle = PositionOracle(definition, oracleImage, carrySkip: false);
                return trace.Matches.SequenceEqual(oracle) &&
                       Snapshot(image, scenario.Base, scenario.Length).SequenceEqual(Snapshot(oracleImage, scenario.Base, scenario.Length));
            }));

        Property(seed, "determinism: the same inputs give the same trace and bytes", Prop.ForAll(
            Arb.From(Scenarios()),
            scenario =>
            {
                var (definition, first) = Build(scenario);
                var second = first.Clone();
                return Same(NclFindReplaceReference.Run(definition, first), NclFindReplaceReference.Run(definition, second)) &&
                       Snapshot(first, scenario.Base, scenario.Length).SequenceEqual(Snapshot(second, scenario.Base, scenario.Length));
            }));

        Property(seed, "bounds: writes start inside the range, never at 0, and respect the count", Prop.ForAll(
            Arb.From(Scenarios()),
            scenario =>
            {
                var (definition, image) = Build(scenario);
                var trace = NclFindReplaceReference.Run(definition, image);
                var low = Math.Min(definition.Start, definition.Stop);
                var high = Math.Max(definition.Start, definition.Stop);
                var reversedWithCount = definition.Stop < definition.Start && definition.CountLimit > 0;
                var left = reversedWithCount ? Math.Max(0L, definition.CountLimit - (long)definition.Start) : long.MaxValue;
                return trace.Matches.All(match => match.Address >= low && match.Address < high) &&
                       trace.Writes.All(write => write.Address != 0) &&
                       (definition.CountLimit == 0 || trace.Matches.Count <= definition.CountLimit) &&
                       trace.Matches.Count <= left;
            }));

        Property(seed, "reversal: a reversed range with count 0 equals the forward range", Prop.ForAll(
            Arb.From(Scenarios()),
            scenario =>
            {
                var (definition, image) = Build(scenario with { CountLimit = 0 });
                var forward = definition with
                {
                    Start = Math.Min(definition.Start, definition.Stop),
                    Stop = Math.Max(definition.Start, definition.Stop)
                };
                var backward = forward with { Start = forward.Stop, Stop = forward.Start };
                return Same(NclFindReplaceReference.Run(forward, image.Clone()), NclFindReplaceReference.Run(backward, image.Clone()));
            }));

        Property(seed, "classical: inside one fully mapped chunk the PRX is leftmost non-overlapping search", Prop.ForAll(
            Arb.From(Scenarios()),
            scenario =>
            {
                var (definition, image) = Build(scenario with { HoleLength = 0 });
                if (definition.Stop <= definition.Start ||
                    definition.Original.Count != definition.Replacement.Count)
                {
                    return true;
                }

                var step = (ulong)(NclFindReplaceReference.ScanChunk - definition.Original.Count);
                var chunkEnd = (ulong)definition.Start + NclFindReplaceReference.ScanChunk;
                if ((ulong)definition.Stop - definition.Start > step ||
                    image.Describe(definition.Start, chunkEnd) != NclGuestImage.RangeContent.Immutable)
                {
                    return true;
                }

                var expected = Greedy(definition, image);
                var trace = NclFindReplaceReference.Run(definition, image);
                return trace.Matches.Select(match => (ulong)match.Address).SequenceEqual(expected);
            }));

        Property(seed, "policies: with no uncertain memory every chunk read policy agrees", Prop.ForAll(
            Arb.From(Scenarios()),
            scenario =>
            {
                var (definition, image) = Build(scenario with { HoleLength = 0 });
                var low = Math.Min(definition.Start, definition.Stop);
                var high = Math.Max(definition.Start, definition.Stop);
                if ((image.Describe(low, (ulong)high + NclFindReplaceReference.ScanChunk) &
                     (NclGuestImage.RangeContent.Unmapped | NclGuestImage.RangeContent.Volatile)) != 0)
                {
                    return true;
                }

                var faithful = NclFindReplaceReference.Run(definition, image.Clone());
                return Same(faithful, NclFindReplaceReference.Run(definition, image.Clone(), NclChunkReadPolicy.SkipUncertain)) &&
                       Same(faithful, NclFindReplaceReference.Run(definition, image.Clone(), NclChunkReadPolicy.ReadUncertain));
            }));
    }

    private static Gen<Scenario> Scenarios() =>
        from baseAddress in Gen.Elements(0u, 0x10000u, 0xFFFF8000u)
        from length in Gen.Choose(0x20, 0x3000)
        from seed in Gen.Choose(0, int.MaxValue)
        from holeOffset in Gen.Choose(0, 0x3000)
        from holeLength in Gen.Elements(0, 0, 0x10, 0x800)
        from startOffset in Gen.Choose(-0x100, 0x3100)
        from stopOffset in Gen.Choose(-0x100, 0x3100)
        from count in Gen.Elements(0, 0, 0, 1, 2, 5)
        from patternLength in Gen.Choose(1, 6)
        from original in Gen.ArrayOf(Gen.Elements((byte)0, (byte)1, (byte)2), patternLength)
        from sameLength in Gen.Elements(true, true, true, false)
        from replacementLength in Gen.Choose(1, 6)
        from replacement in Gen.ArrayOf(Gen.Elements((byte)0, (byte)1, (byte)2, (byte)3), sameLength ? patternLength : replacementLength)
        select new Scenario(baseAddress, length, seed, holeOffset, holeLength, startOffset, stopOffset, count, original, replacement);

    private static (NclFindReplaceDefinition Definition, NclGuestImage Image) Build(Scenario scenario)
    {
        var random = new Random(scenario.Seed);
        var bytes = new byte[scenario.Length];
        for (var index = 0; index < bytes.Length; index++)
        {
            bytes[index] = (byte)random.Next(3);
        }

        for (var plant = random.Next(4); plant > 0; plant--)
        {
            var at = random.Next(bytes.Length);
            for (var index = 0; index < scenario.Original.Length && at + index < bytes.Length; index++)
            {
                bytes[at + index] = scenario.Original[index];
            }
        }

        var regions = new List<NclGuestRegion>();
        var holeStart = Math.Min(scenario.HoleOffset, bytes.Length);
        var holeEnd = Math.Min(holeStart + scenario.HoleLength, bytes.Length);
        if (scenario.HoleLength == 0 || holeStart == holeEnd)
        {
            regions.Add(new NclGuestRegion(scenario.Base, bytes, NclGuestRegionClass.ImmutableCode));
        }
        else
        {
            if (holeStart > 0)
            {
                regions.Add(new NclGuestRegion(scenario.Base, bytes[..holeStart], NclGuestRegionClass.ImmutableCode));
            }

            if (holeEnd < bytes.Length)
            {
                regions.Add(new NclGuestRegion(scenario.Base + (uint)holeEnd, bytes[holeEnd..], NclGuestRegionClass.ImmutableCode));
            }
        }

        if (regions.Count == 0)
        {
            regions.Add(new NclGuestRegion(scenario.Base, bytes, NclGuestRegionClass.ImmutableCode));
        }

        var definition = Def(Clamp(scenario.Base, scenario.StartOffset), Clamp(scenario.Base, scenario.StopOffset), scenario.CountLimit, scenario.Original, scenario.Replacement);
        return (definition, NclGuestImage.Create(regions));
    }

    private static uint Clamp(uint baseAddress, int offset) =>
        (uint)Math.Clamp((long)baseAddress + offset, 0L, uint.MaxValue);

    // Independent oracle: walks every start address once, in order, and
    // derives the chunk from the address instead of nesting two loops.
    private static List<NclFindReplaceMatch> PositionOracle(
        NclFindReplaceDefinition definition,
        NclGuestImage image,
        bool carrySkip,
        bool ignoreSwapCounter = false)
    {
        ulong low = definition.Start;
        ulong high = definition.Stop;
        ulong counter = 0;
        if (high < low)
        {
            counter = ignoreSwapCounter ? 0 : low;
            (low, high) = (high, low);
        }

        var step = (ulong)(NclFindReplaceReference.ScanChunk - definition.Original.Count);
        var matches = new List<NclFindReplaceMatch>();
        int[] snapshot = [];
        var readable = false;
        ulong chunkStart = 0;
        ulong skipUntil = 0;
        for (var position = low; position < high; position++)
        {
            var start = low + (((position - low) / step) * step);
            if (position == start)
            {
                chunkStart = start;
                snapshot = Snapshot(image, start, NclFindReplaceReference.ScanChunk);
                readable = snapshot.All(value => value >= 0);
                if (!carrySkip)
                {
                    skipUntil = 0;
                }
            }

            if (!readable || (definition.CountLimit > 0 && counter >= (ulong)definition.CountLimit) || position < skipUntil)
            {
                continue;
            }

            var offset = (int)(position - chunkStart);
            if (!definition.Original.Select((value, index) => snapshot[offset + index] == value).All(equal => equal))
            {
                continue;
            }

            if (position != 0)
            {
                image.TryWrite(position, definition.Replacement);
            }

            matches.Add(new NclFindReplaceMatch((uint)position, position != 0));
            skipUntil = position + (ulong)definition.Replacement.Count;
            counter++;
        }

        return matches;
    }

    private static List<ulong> Greedy(NclFindReplaceDefinition definition, NclGuestImage image)
    {
        var low = (ulong)definition.Start;
        var high = (ulong)definition.Stop;
        var bytes = Snapshot(image, low, (int)(high - low) + definition.Original.Count);
        var result = new List<ulong>();
        var position = low;
        while (position < high && (definition.CountLimit == 0 || result.Count < definition.CountLimit))
        {
            var offset = (int)(position - low);
            if (definition.Original.Select((value, index) => bytes[offset + index] == value).All(equal => equal))
            {
                result.Add(position);
                position += (ulong)definition.Replacement.Count;
            }
            else
            {
                position++;
            }
        }

        return result;
    }

    private static int[] Snapshot(NclGuestImage image, ulong start, int length)
    {
        var values = new int[length];
        for (var index = 0; index < length; index++)
        {
            values[index] = image.TryReadByte(start + (ulong)index, out var value) ? value : -1;
        }

        return values;
    }

    // D7-L: NormalizedText reads an overflowing line by its text, never proves
    // it, and leaves every other defect and every short line unchanged.
    private static void NormalizedFidelity()
    {
        var original = Enumerable.Range(1, 25).Select(value => (byte)value).ToArray();
        var replacement = original.Select(value => (byte)(value ^ 0xFF)).ToArray();
        var second = $"B {Convert.ToHexString(original)} {Convert.ToHexString(replacement)}";
        Assert(second.Length >= NclFindReplaceReference.LineBufferSize, "The probe line must overflow lineBuf[100].");
        var (cheat, status, lines) = Parse("B 00010000 00010100", second);
        var image = CodeImage(0x3000, (0x40, original));

        var strict = NclFindReplaceQualifier.Qualify(cheat, status, lines, image);
        Assert(strict.Status == NclFindReplaceStatus.Ambiguous &&
               strict.Defect == NclFindReplaceDefect.LineBufferOverflow &&
               strict.Reasons.SequenceEqual([NclFindReplaceReason.DefinitionUndefined]),
            "StrictPrx keeps an overflowing line undefined.");
        var normalized = NclFindReplaceQualifier.Qualify(cheat, status, lines, image, NclFindReplaceFidelity.NormalizedText);
        Assert(normalized.Status == NclFindReplaceStatus.EvidenceRequired &&
               normalized.Reasons.SequenceEqual([NclFindReplaceReason.LegacyRuntimeHazard]) &&
               (normalized.EvidenceRequired & NclFindReplaceEvidence.LegacyRuntimeConfirmation) != 0 &&
               normalized.StaticWrites.Count == 0,
            "NormalizedText must not prove an overflowing line even on an all-code image.");

        var (mismatch, mismatchStatus, mismatchLines) = Parse("B 00010000 00010100", second + "00");
        var both = new[] { NclFindReplaceFidelity.StrictPrx, NclFindReplaceFidelity.NormalizedText }
            .Select(fidelity => NclFindReplaceQualifier.Qualify(mismatch, mismatchStatus, mismatchLines, image, fidelity))
            .ToArray();
        Assert(both.All(item => item.Status == NclFindReplaceStatus.Ambiguous) &&
               both[1].Defect == NclFindReplaceDefect.PatternLengthMismatch &&
               !both[1].Reasons.Contains(NclFindReplaceReason.LegacyRuntimeHazard),
            "A later defect of an overflowing line still decides strictly.");

        var (shortCheat, shortStatus, shortLines) = Parse("B 00010000 00010100", "B 01020304 09080706");
        var shortImage = CodeImage(0x3000, (0x40, O));
        var shortStrict = NclFindReplaceQualifier.Qualify(shortCheat, shortStatus, shortLines, shortImage);
        var shortNormalized = NclFindReplaceQualifier.Qualify(shortCheat, shortStatus, shortLines, shortImage, NclFindReplaceFidelity.NormalizedText);
        Assert(shortStrict.Status == shortNormalized.Status && shortStrict.Reasons.SequenceEqual(shortNormalized.Reasons) &&
               shortStrict.StaticWrites.Count == shortNormalized.StaticWrites.Count,
            "Lines inside the PRX buffer qualify identically in both fidelities.");
    }

    // ---- helpers ----------------------------------------------------------------

    private static (NclCheat Cheat, NclVerifyStat Status, string[] Lines) Parse(params string[] body) =>
        Parse(body, "0");

    private static (NclCheat Cheat, NclVerifyStat Status, string[] Lines) ParseState(string first, string second, string state) =>
        Parse([first, second], state);

    private static (NclCheat Cheat, NclVerifyStat Status, string[] Lines) Parse(string[] body, string state)
    {
        var text = Block(state, body);
        var (cheat, status) = ParseText(text);
        return (cheat, status, SourceLines(text));
    }

    private static string Block(params string[] body) => Block("0", body);

    private static string Block(string state, string[] body) =>
        $"Probe\n{state}\nR3\n{string.Join("\n", body)}\n#\n";

    private static (NclCheat Cheat, NclVerifyStat Status) ParseText(string text)
    {
        var document = NclParser.ReadText(text, "probe.ncl", NclDialect.ArtemisPs3);
        Assert(document.Cheats.Count == 1, "The probe text must parse to exactly one cheat.");
        var verified = NclSemanticVerifier.Verify(document);
        return (document.Cheats[0], verified.Items[0].Status);
    }

    private static string[] SourceLines(string text) => text.Split('\n');

    // ---- bounded replay (G15.2) ---------------------------------------------

    // A modeled write that reaches the next chunk's overlap creates a match
    // the scan of the unmodified image never saw. The bounded replay counts it
    // against its budget, stops before modeling its write, and observes
    // cancellation inside the CPU work.
    private static void ReplayBudgetAndCancellation()
    {
        byte[] original = [0x11, 0x22, 0x33, 0x44];
        byte[] replacement = [0x55, 0x11, 0x22, 0x33];
        var definition = Def(Code, Code + 0x1100, 0, original, replacement);
        var bytes = Pattern(0x3000, (0xFFB, original), (0xFFF, new byte[] { 0x44 }));
        NclGuestImage Fresh() => Image(new NclGuestRegion(Code, (byte[])bytes.Clone(), NclGuestRegionClass.ImmutableCode));

        var initial = 0;
        for (var index = 0; index + original.Length <= 0x1100; index++)
        {
            if (bytes.AsSpan(index, original.Length).SequenceEqual(original))
            {
                initial++;
            }
        }

        var unbounded = NclFindReplaceReference.Run(definition, Fresh());
        Assert(initial == 1 &&
               unbounded.Matches.Count == 2 &&
               !unbounded.BudgetExceeded &&
               unbounded.Matches[0].Address == Code + 0xFFB &&
               unbounded.Matches[1].Address == Code + 0xFFC,
            "A modeled write reaching the next chunk creates a replay-only match.");

        var exact = NclFindReplaceReference.Run(definition, Fresh(), NclChunkReadPolicy.Faithful, 2, CancellationToken.None);
        Assert(!exact.BudgetExceeded &&
               exact.Matches.SequenceEqual(unbounded.Matches) &&
               exact.Writes.Count == unbounded.Writes.Count,
            "A budget equal to the replay's matches is not exceeded and changes nothing.");

        var bounded = NclFindReplaceReference.Run(definition, Fresh(), NclChunkReadPolicy.Faithful, initial, CancellationToken.None);
        Assert(bounded.BudgetExceeded &&
               bounded.Matches.Count == 1 &&
               bounded.Writes.Count == 1,
            "The replay-only match exceeds a budget sized by the initial scan; its write is never modeled.");

        var zero = NclFindReplaceReference.Run(definition, Fresh(), NclChunkReadPolicy.Faithful, 0, CancellationToken.None);
        Assert(zero.BudgetExceeded && zero.Matches.Count == 0 && zero.Writes.Count == 0,
            "A spent budget models no match at all.");

        using (var cancelled = new CancellationTokenSource())
        {
            cancelled.Cancel();
            Assert(ThrowsCancelled(() => NclFindReplaceReference.Run(
                    definition, Fresh(), NclChunkReadPolicy.Faithful, int.MaxValue, cancelled.Token)),
                "A replay cancelled before it starts never returns a trace.");
        }

        // Cancellation during the CPU work: every offset compares 0x7FF equal
        // bytes before it fails, so the 4 MiB range cannot finish in 50 ms.
        var slowOriginal = new byte[0x800];
        slowOriginal[^1] = 1;
        var slow = Def(Code, Code + 0x400000, 0, slowOriginal, new byte[0x800]);
        var slowImage = Image(new NclGuestRegion(Code, new byte[0x400000], NclGuestRegionClass.ImmutableCode));
        using var soon = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
        var clock = System.Diagnostics.Stopwatch.StartNew();
        Assert(ThrowsCancelled(() => NclFindReplaceReference.Run(
                slow, slowImage, NclChunkReadPolicy.Faithful, int.MaxValue, soon.Token)) &&
               clock.Elapsed < TimeSpan.FromSeconds(10),
            "A replay cancelled mid-scan stops cooperatively inside the scan loop.");
    }

    private static bool ThrowsCancelled(Action action)
    {
        try
        {
            action();
            return false;
        }
        catch (OperationCanceledException)
        {
            return true;
        }
    }

    private static NclFindReplaceDefinition Def(uint start, uint stop, int count, byte[] original, byte[] replacement) =>
        new(start, stop, count, original, replacement);

    private static NclGuestImage Image(params NclGuestRegion[] regions) => NclGuestImage.Create(regions);

    private static NclGuestImage CodeImage(int length, params (int Offset, byte[] Bytes)[] plants) =>
        Image(new NclGuestRegion(Code, Pattern(length, plants), NclGuestRegionClass.ImmutableCode));

    private static byte[] Pattern(int length, params (int Offset, byte[] Bytes)[] plants)
    {
        var bytes = new byte[length];
        foreach (var (offset, plant) in plants)
        {
            plant.CopyTo(bytes, offset);
        }

        return bytes;
    }

    private static byte[] Read(NclGuestImage image, ulong start, int length) =>
        Snapshot(image, start, length).Select(value => (byte)value).ToArray();

    private static string Writes(NclFindReplaceTrace trace) =>
        string.Join(",", trace.Writes.Where(write => write.Applied).Select(write => write.Address.ToString("X", CultureInfo.InvariantCulture)));

    private static bool Same(NclFindReplaceTrace left, NclFindReplaceTrace right) =>
        left.ChunksRead == right.ChunksRead &&
        left.ChunksSkipped == right.ChunksSkipped &&
        left.Matches.SequenceEqual(right.Matches) &&
        left.Writes.Select(write => (write.Address, write.Applied, Convert.ToHexString(write.Bytes.ToArray())))
            .SequenceEqual(right.Writes.Select(write => (write.Address, write.Applied, Convert.ToHexString(write.Bytes.ToArray()))));

    private static void MustThrow(Action action, string message)
    {
        try
        {
            action();
        }
        catch (ArgumentException)
        {
            return;
        }

        throw new InvalidOperationException(message);
    }

    private static ulong ResolveSeed()
    {
        var value = Environment.GetEnvironmentVariable("R3_FSCHECK_SEED");
        if (string.IsNullOrWhiteSpace(value))
        {
            return DefaultSeed;
        }

        return value.Equals("random", StringComparison.OrdinalIgnoreCase)
            ? (ulong)Random.Shared.NextInt64(1, long.MaxValue)
            : ulong.Parse(value, NumberStyles.None, CultureInfo.InvariantCulture);
    }

    private static void Property(ulong seed, string name, Property property)
    {
        var config = Config.QuickThrowOnFailure
            .WithMaxTest(MaxTest)
            .WithQuietOnSuccess(true)
            .WithReplay(FSharpOption<Replay>.Some(new Replay(new Rnd(seed), FSharpOption<int>.None)));
        try
        {
            Check.One(name, config, property);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException(
                $"NclFindReplace property failed: {name}. Seed {seed} (R3_FSCHECK_SEED={seed}).{Environment.NewLine}{ex.Message}",
                ex);
        }
    }

    private static void Assert(bool condition, string message) =>
        TestAssert.Assert(condition, message);
}
