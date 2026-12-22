using System.Security.Cryptography;
using R3Config.Mdl;
using R3Config.PineHelper;
using R3Config.Svc;

namespace R3Config.Tests;

// D2(b)/D4/D5 evidence contract on synthetic data only. The strongest result
// is ConfirmedForTestedConfiguration; it never means Artemis equivalence and
// production lowering still refuses every Opcode B cheat (D2(a)).
internal static class NclRestrictedValidatorT
{
    private const uint CodeStart = 0x00010000;
    private const uint CodeSize = 0x2000;
    private static readonly byte[] Original = [0x01, 0x02, 0x03, 0x04];
    private static readonly byte[] Replacement = [0x09, 0x08, 0x07, 0x06];
    private static readonly NclEvidenceConfiguration Expected = new(
        "BLUS30001", "01.00", "PPU-" + new string('a', 40), "0.0.37-18000", new string('1', 64), new string('2', 64));

    public static void Run()
    {
        var (cheat, qualification) = Cheat("B 00010000 00010100", "B 01020304 09080706");
        Assert(qualification.Status == NclFindReplaceStatus.EvidenceRequired &&
               qualification.Reasons.SequenceEqual([NclFindReplaceReason.ImageUnavailable]),
            "The probe cheat must be strictly EvidenceRequired, waiting only for the image.");
        Assert(!NclStaticLowerer.Lower(cheat).IsOk, "Production still refuses Opcode B (D2(a)).");

        var policy = new NclRestrictedPolicy();
        var readback = new NclReadbackRun(Expected, "boot-3", After());
        var confirmed = Evaluate(cheat, qualification, [Run("boot-1"), Run("boot-2")], readback, policy);
        Assert(confirmed.Status == NclRestrictedStatus.ConfirmedForTestedConfiguration && confirmed.Scope == Expected &&
               confirmed.Writes.Select(write => write.Address).SequenceEqual([CodeStart + 0x40]) && confirmed.MatchCount == 1,
            "Two agreeing boots and a matching readback confirm the tested configuration only.");

        Expect(Evaluate(cheat, qualification, [Run("boot-1")], readback, policy), NclRestrictedStatus.EvidenceIncomplete, NclRestrictedReason.TooFewRuns);
        Assert(Evaluate(cheat, qualification, [Run("boot-1")], readback, policy with { RequiredRuns = 1 }).Status ==
               NclRestrictedStatus.ConfirmedForTestedConfiguration, "D5(a) would accept one boot; D5(b) is the default.");
        Expect(Evaluate(cheat, qualification, [Run("boot-1"), Run("boot-1")], readback, policy), NclRestrictedStatus.Rejected, NclRestrictedReason.SameBootRepeated);
        Expect(Evaluate(cheat, qualification, [Run("boot-1"), Run("boot-2") with { CodeSha256 = new string('F', 64) }], readback, policy),
            NclRestrictedStatus.Rejected, NclRestrictedReason.RunsDisagree);
        Expect(Evaluate(cheat, qualification, [Run("boot-1"), Run("boot-2") with { Configuration = Expected with { Rpcs3Build = "other" } }], readback, policy),
            NclRestrictedStatus.Rejected, NclRestrictedReason.ConfigurationMismatch);
        Expect(Evaluate(cheat, qualification, [Run("boot-1") with { ZeroPatchesApplied = false }, Run("boot-2")], readback, policy),
            NclRestrictedStatus.Rejected, NclRestrictedReason.PatchesApplied);
        Expect(Evaluate(cheat, qualification, [Run("boot-1", find => find with { OccurrencesOutsideCode = 1 }), Run("boot-2", find => find with { OccurrencesOutsideCode = 1 })], readback, policy),
            NclRestrictedStatus.Rejected, NclRestrictedReason.OccurrenceOutsideCode);
        Expect(Evaluate(cheat, qualification, [Run("boot-1", NoMatch), Run("boot-2", NoMatch)], readback, policy),
            NclRestrictedStatus.Rejected, NclRestrictedReason.NoMatchInCode);
        Expect(Evaluate(cheat, qualification, [Run("boot-1", find => find with { ChunkOutcomeInvariant = false }), Run("boot-2", find => find with { ChunkOutcomeInvariant = false })], readback, policy),
            NclRestrictedStatus.Rejected, NclRestrictedReason.ChunkOutcomeDependsOnMapping);
        Expect(Evaluate(cheat, qualification, [Run("boot-1", Outside), Run("boot-2", Outside)], readback, policy),
            NclRestrictedStatus.Rejected, NclRestrictedReason.MatchOutsideCode);
        Expect(NclRestrictedValidator.Evaluate(cheat, qualification, Expected, [Run("boot-1"), Run("boot-2")], readback,
                [new NclAddressRange(CodeStart + 0x42, CodeStart + 0x44)], policy),
            NclRestrictedStatus.Rejected, NclRestrictedReason.OverlapsEnabledPatch);

        Expect(Evaluate(cheat, qualification, [Run("boot-1"), Run("boot-2")], readback, policy with { MaxMatchesWithoutConfirmation = 0 }),
            NclRestrictedStatus.OwnerConfirmationRequired, NclRestrictedReason.MatchCountAboveLimit);
        Assert(NclRestrictedValidator.Evaluate(cheat, qualification, Expected, [Run("boot-1"), Run("boot-2")], null, [],
                   policy with { MaxMatchesWithoutConfirmation = 0 }, ownerConfirmedMatchCount: true).Status == NclRestrictedStatus.ReadbackRequired,
            "An owner-confirmed match count still needs the readback boot.");
        Expect(Evaluate(cheat, qualification, [Run("boot-1"), Run("boot-2")], null, policy), NclRestrictedStatus.ReadbackRequired, NclRestrictedReason.ReadbackMissing);
        Expect(Evaluate(cheat, qualification, [Run("boot-1"), Run("boot-2")], readback with { CodeSha256 = new string('0', 64) }, policy),
            NclRestrictedStatus.Rejected, NclRestrictedReason.ReadbackMismatch);
        Expect(Evaluate(cheat, qualification, [Run("boot-1"), Run("boot-2")], readback with { SessionMarker = "boot-2" }, policy),
            NclRestrictedStatus.Rejected, NclRestrictedReason.ReadbackFromEvidenceBoot);
        Expect(Evaluate(cheat, qualification, [Run("boot-1"), Run("boot-2")], readback with { Configuration = Expected with { SettingsSha256 = new string('9', 64) } }, policy),
            NclRestrictedStatus.Rejected, NclRestrictedReason.ConfigurationMismatch);

        static NclEvidenceFind NoWrites(NclEvidenceFind find) => find with { ModelWrites = [] };
        static NclEvidenceFind WrongBytes(NclEvidenceFind find) =>
            find with { ModelWrites = [new NclGuestWrite(CodeStart + 0x40, Original, true)] };
        static NclEvidenceFind DuplicateWrite(NclEvidenceFind find) =>
            find with { ModelWrites = [find.ModelWrites[0], find.ModelWrites[0]] };

        Expect(Evaluate(cheat, qualification, [Run("boot-1", NoWrites), Run("boot-2", NoWrites)], readback, policy),
            NclRestrictedStatus.Rejected, NclRestrictedReason.MissingModelWrites);
        Expect(Evaluate(cheat, qualification, [Run("boot-1", WrongBytes), Run("boot-2", WrongBytes)], readback, policy),
            NclRestrictedStatus.Rejected, NclRestrictedReason.ReplacementMismatch);
        Expect(Evaluate(cheat, qualification, [Run("boot-1", DuplicateWrite), Run("boot-2", DuplicateWrite)], readback, policy),
            NclRestrictedStatus.Rejected, NclRestrictedReason.OverlappingModelWrites);
        Expect(Evaluate(cheat, qualification, [Run("boot-1"), Run("")], readback, policy),
            NclRestrictedStatus.Rejected, NclRestrictedReason.InvalidEvidence);

        // A hazard (D7-L normalized long line) and anything not strictly
        // EvidenceRequired can never be confirmed, whatever the evidence says.
        var longOriginal = Convert.ToHexString(Enumerable.Range(1, 25).Select(value => (byte)value).ToArray());
        var (longCheat, _) = Cheat("B 00010000 00010100", $"B {longOriginal} {longOriginal.Replace('1', '2')}");
        var status = NclSemanticVerifier.Verify(NclParser.ReadText(Text("B 00010000 00010100", $"B {longOriginal} {longOriginal.Replace('1', '2')}"), "probe.ncl", NclDialect.ArtemisPs3)).Items[0].Status;
        var hazard = NclFindReplaceQualifier.Qualify(longCheat, status, Text("B 00010000 00010100", $"B {longOriginal} {longOriginal.Replace('1', '2')}").Split('\n'), fidelity: NclFindReplaceFidelity.NormalizedText);
        Expect(Evaluate(longCheat, hazard, [Run("boot-1"), Run("boot-2")], readback, policy), NclRestrictedStatus.Rejected, NclRestrictedReason.LegacyRuntimeHazard);
        var ambiguous = NclFindReplaceQualifier.Qualify(longCheat, status, Text("B 00010000 00010100", $"B {longOriginal} {longOriginal.Replace('1', '2')}").Split('\n'));
        Expect(Evaluate(longCheat, ambiguous, [Run("boot-1"), Run("boot-2")], readback, policy), NclRestrictedStatus.Rejected, NclRestrictedReason.NotEvidenceRequired);

        EndToEnd(cheat, qualification).GetAwaiter().GetResult();
        Console.WriteLine("Restricted code-only contract PASS (D2(b) conditions, D4 limit, D5 two-boot agreement and readback; synthetic only).");
    }

    // Helper evidence from the fake server, mapped field by field into the
    // Core contract: two boots, then a readback of the patched code.
    private static async Task EndToEnd(NclCheat cheat, NclFindReplaceQualification qualification)
    {
        var limits = new PineLimits { BatchDeadline = TimeSpan.FromSeconds(2), SessionDeadline = TimeSpan.FromSeconds(20) };
        var runs = new List<NclEvidenceRun>();
        foreach (var marker in new[] { "boot-1", "boot-2" })
        {
            await using var server = new FakePineServer();
            server.Map(CodeStart, Code());
            var plan = new PinePlan(server.Port, Expected.Serial, Expected.AppVersion, Expected.PpuHash, CodeStart, CodeSize,
                [new PineFindPlan(4, CodeStart, CodeStart + 0x100, 0, Convert.ToHexString(Original), Convert.ToHexString(Replacement))]);
            var evidence = await PineSession.CollectAsync(plan, limits, CancellationToken.None);
            runs.Add(new NclEvidenceRun(Expected, marker, true, CodeStart, CodeSize, evidence.CodeSha256, evidence.ModelAfterCodeSha256,
                evidence.Finds.Select(find => new NclEvidenceFind(find.Line, find.MatchesInCode, find.OccurrencesOutsideCode, find.ChunkOutcomeInvariant,
                    find.ModelWrites.Select(write => new NclGuestWrite(write.Address, Replacement, write.Applied)).ToArray())).ToArray()));
        }

        var readback = new NclReadbackRun(Expected, "boot-3", After());
        var verdict = NclRestrictedValidator.Evaluate(cheat, qualification, Expected, runs, readback, [], new NclRestrictedPolicy());
        Assert(verdict.Status == NclRestrictedStatus.ConfirmedForTestedConfiguration,
            $"Fake-server evidence must satisfy the contract end to end; got {verdict.Status} [{string.Join(", ", verdict.Reasons)}].");
    }

    // ---- helpers ----------------------------------------------------------------

    private static NclRestrictedVerdict Evaluate(
        NclCheat cheat, NclFindReplaceQualification qualification, IReadOnlyList<NclEvidenceRun> runs, NclReadbackRun? readback, NclRestrictedPolicy policy) =>
        NclRestrictedValidator.Evaluate(cheat, qualification, Expected, runs, readback, [], policy);

    private static NclEvidenceRun Run(string marker, Func<NclEvidenceFind, NclEvidenceFind>? change = null)
    {
        var find = new NclEvidenceFind(4, [CodeStart + 0x40], 0, true, [new NclGuestWrite(CodeStart + 0x40, Replacement, true)]);
        return new NclEvidenceRun(Expected, marker, true, CodeStart, CodeSize,
            Convert.ToHexString(SHA256.HashData(Code())), After(), [change?.Invoke(find) ?? find]);
    }

    private static NclEvidenceFind NoMatch(NclEvidenceFind find) => find with { MatchesInCode = [], ModelWrites = [] };

    private static NclEvidenceFind Outside(NclEvidenceFind find) =>
        find with { MatchesInCode = [CodeStart + CodeSize + 0x10], ModelWrites = [new NclGuestWrite(CodeStart + CodeSize + 0x10, Replacement, true)] };

    private static byte[] Code()
    {
        var code = new byte[CodeSize];
        Original.CopyTo(code, 0x40);
        return code;
    }

    private static string After()
    {
        var code = Code();
        Replacement.CopyTo(code, 0x40);
        return Convert.ToHexString(SHA256.HashData(code));
    }

    private static string Text(string first, string second) => $"Probe\n0\nR3\n{first}\n{second}\n#\n";

    private static (NclCheat Cheat, NclFindReplaceQualification Qualification) Cheat(string first, string second)
    {
        var text = Text(first, second);
        var document = NclParser.ReadText(text, "probe.ncl", NclDialect.ArtemisPs3);
        var status = NclSemanticVerifier.Verify(document).Items[0].Status;
        return (document.Cheats[0], NclFindReplaceQualifier.Qualify(document.Cheats[0], status, text.Split('\n')));
    }

    private static void Expect(NclRestrictedVerdict verdict, NclRestrictedStatus status, NclRestrictedReason reason)
    {
        Assert(verdict.Status == status && verdict.Reasons.Contains(reason) && (status == NclRestrictedStatus.ConfirmedForTestedConfiguration) == (verdict.Scope is not null),
            $"Expected {status}/{reason}, got {verdict.Status} [{string.Join(", ", verdict.Reasons)}].");
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }
}
