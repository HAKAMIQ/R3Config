using System.IO;

namespace R3Config.Tests;

// P2 engineering-foundation cases: architecture contracts, property tests,
// local-store failure injection and golden/characterization tests. Registered
// through NoteCases so Program.cs stays under its 400-line contract.
internal static class FoundationCases
{
    public static bool TryRun(TestRunner runner, string[] args)
    {
        if (args.Length != 1)
        {
            return false;
        }

        switch (args[0].ToLowerInvariant())
        {
            case "--arch-contracts-only":
                runner.RunCase(nameof(ArchContractT), ArchContractT.Run);
                runner.RunCase(nameof(DesignSystemContractT), DesignSystemContractT.Run);
                runner.RunCase(nameof(SuiteRegistrationT), SuiteRegistrationT.Run);
                return true;
            case "--patch-answers-only":
                runner.RunCase(nameof(PatchAnswerT), PatchAnswerT.Run);
                return true;
            case "--property-only":
                runner.RunCase(nameof(NclParserPropertyT), NclParserPropertyT.Run);
                return true;
            case "--characterization-only":
                runner.RunCase(nameof(KnowledgeValidateCharT), KnowledgeValidateCharT.Run);
                runner.RunCase(nameof(NclCorpusGoldenT), NclCorpusGoldenT.Run);
                runner.RunCase(nameof(RecSyncMergeGoldenT), RecSyncMergeGoldenT.Run);
                runner.RunCase(nameof(HCanCatGoldenT), HCanCatGoldenT.Run);
                return true;
            case "--game-launch-only":
                runner.RunCase(nameof(GameLaunchT), GameLaunchT.Run);
                return true;
            case "--ncl-launch-coverage-only":
                runner.RunCase(nameof(NclLaunchCoverageT), NclLaunchCoverageT.Run);
                return true;
            case "--ncl-evidence-only":
                runner.RunCase(nameof(NclEvidenceDialogT), NclEvidenceDialogT.Run);
                return true;
            case "--ncl-matrix-only":
                runner.RunCase(nameof(NclCapabilityMatrixT), NclCapabilityMatrixT.Run);
                return true;
            case "--ncl-findreplace-only":
                runner.RunCase(nameof(NclFindReplaceReferenceT), NclFindReplaceReferenceT.Run);
                runner.RunCase(nameof(NclFindReplaceCoverageT), NclFindReplaceCoverageT.Run);
                return true;
            case "--ncl-legacy-only":
                runner.RunCase(nameof(NclLegacyCompatT), NclLegacyCompatT.Run);
                return true;
            case "--pine-helper-only":
                runner.RunCase(nameof(PineHelperT), PineHelperT.Run);
                return true;
            case "--ncl-restricted-only":
                runner.RunCase(nameof(NclRestrictedValidatorT), NclRestrictedValidatorT.Run);
                return true;
            case "--ncl-live-only":
                runner.RunCase(nameof(NclLiveEvidenceT), NclLiveEvidenceT.Run);
                return true;
            case "--cheat-discovery-only":
                runner.RunCase(nameof(CheatDiscoveryT), CheatDiscoveryT.Run);
                runner.RunCase(nameof(CheatDiscoveryVmT), CheatDiscoveryVmT.Run);
                return true;
            case "--code-analysis-only":
                runner.RunCase(nameof(PpuStoreAnalysisT), PpuStoreAnalysisT.Run);
                runner.RunCase(nameof(PpuWriteWatchT), PpuWriteWatchT.Run);
                runner.RunCase(nameof(GdbWatchT), GdbWatchT.Run);
                return true;
            case "--memory-map-only":
                runner.RunCase(nameof(GuestMemoryMapT), GuestMemoryMapT.Run);
                return true;
            case "--sweep-only":
                runner.RunCase(nameof(GuestSweepT), GuestSweepT.Run);
                return true;
            case "--sweep-measure":
                runner.RunCase(nameof(GuestSweepMeasureT), GuestSweepMeasureT.Run);
                return true;
            case "--window-input-only":
                runner.RunCase(nameof(WindowInputT), WindowInputT.Run);
                return true;
            case "--snapshot-bridge-only":
                runner.RunCase(nameof(SnapshotBridgeT), SnapshotBridgeT.Run);
                return true;
            case "--hcanary-only":
                runner.RunCase(nameof(HCanTst), HCanTst.Run);
                return true;
            case "--runtime-a11y-only":
                runner.RunCase(nameof(RuntimeViewUiT), UiGate.RunRuntimeView);
                return true;
            case "--store-faults-only":
                runner.RunCase(nameof(LocalStoreFaultT), LocalStoreFaultT.Run);
                return true;
            default:
                return false;
        }
    }

    public static void RunAll(TestRunner runner)
    {
        runner.RunCase(nameof(ArchContractT), ArchContractT.Run);
        runner.RunCase(nameof(DesignSystemContractT), DesignSystemContractT.Run);
        runner.RunCase(nameof(PatchAnswerT), PatchAnswerT.Run);
        runner.RunCase(nameof(NclParserPropertyT), NclParserPropertyT.Run);
        runner.RunCase(nameof(LocalStoreFaultT), LocalStoreFaultT.Run);
        runner.RunCase(nameof(KnowledgeValidateCharT), KnowledgeValidateCharT.Run);
        runner.RunCase(nameof(NclCorpusGoldenT), NclCorpusGoldenT.Run);
        runner.RunCase(nameof(RecSyncMergeGoldenT), RecSyncMergeGoldenT.Run);
        runner.RunCase(nameof(HCanCatGoldenT), HCanCatGoldenT.Run);
        runner.RunCase(nameof(GameLaunchT), GameLaunchT.Run);
        runner.RunCase(nameof(NclEvidenceDialogT), NclEvidenceDialogT.Run);
        runner.RunCase(nameof(NclLiveEvidenceT), NclLiveEvidenceT.Run);
        runner.RunCase(nameof(NclCapabilityMatrixT), NclCapabilityMatrixT.Run);
        runner.RunCase(nameof(NclLaunchCoverageT), NclLaunchCoverageT.Run);
        runner.RunCase(nameof(NclFindReplaceReferenceT), NclFindReplaceReferenceT.Run);
        runner.RunCase(nameof(NclFindReplaceCoverageT), NclFindReplaceCoverageT.Run);
        runner.RunCase(nameof(NclLegacyCompatT), NclLegacyCompatT.Run);
        runner.RunCase(nameof(PineHelperT), PineHelperT.Run);
        runner.RunCase(nameof(NclRestrictedValidatorT), NclRestrictedValidatorT.Run);
        runner.RunCase(nameof(CheatDiscoveryT), CheatDiscoveryT.Run);
        runner.RunCase(nameof(CheatDiscoveryVmT), CheatDiscoveryVmT.Run);
        runner.RunCase(nameof(PpuStoreAnalysisT), PpuStoreAnalysisT.Run);
        runner.RunCase(nameof(PpuWriteWatchT), PpuWriteWatchT.Run);
        runner.RunCase(nameof(GdbWatchT), GdbWatchT.Run);
        runner.RunCase(nameof(GuestMemoryMapT), GuestMemoryMapT.Run);
        runner.RunCase(nameof(GuestSweepT), GuestSweepT.Run);
        runner.RunCase(nameof(WindowInputT), WindowInputT.Run);
        runner.RunCase(nameof(SnapshotBridgeT), SnapshotBridgeT.Run);
        runner.RunCase(nameof(SuiteRegistrationT), SuiteRegistrationT.Run);
        RunFormerOptionSuites(runner);
    }

    // Suites that only an option used to reach, so no gate noticed when one broke.
    private static void RunFormerOptionSuites(TestRunner runner)
    {
        var root = Directory.CreateTempSubdirectory("R3ConfigOptionSuites").FullName;
        try
        {
            string Sub(string name) => Directory.CreateDirectory(Path.Combine(root, name)).FullName;
            ReviewFixesT.Run(runner, Sub("review"), finding: null);
            CpuEvidenceRuntimeT.Run(runner, Sub("cpu"));
            runner.RunCase(nameof(Bf4NclVersionTraceT), () => Bf4NclVersionTraceT.Run(Sub("bf4")));
            runner.RunCase(nameof(NclGlobalBatchTraceT), NclGlobalBatchTraceT.Run);
            runner.RunCase(nameof(NclSameSerialVersionT), NclSameSerialVersionT.Run);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
