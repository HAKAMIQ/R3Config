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
        runner.RunCase(nameof(NclParserPropertyT), NclParserPropertyT.Run);
        runner.RunCase(nameof(LocalStoreFaultT), LocalStoreFaultT.Run);
        runner.RunCase(nameof(KnowledgeValidateCharT), KnowledgeValidateCharT.Run);
        runner.RunCase(nameof(NclCorpusGoldenT), NclCorpusGoldenT.Run);
        runner.RunCase(nameof(RecSyncMergeGoldenT), RecSyncMergeGoldenT.Run);
        runner.RunCase(nameof(HCanCatGoldenT), HCanCatGoldenT.Run);
    }
}
