using System.IO;
using System.Text.RegularExpressions;

namespace R3Config.Tests;

// A case that only an option starts is outside Full Tests and RelTest, and it can
// break unnoticed: the interactive Apply test did, after Apply began to ask
// whether to start the game. Every such case is listed here with its reason.
internal static partial class SuiteRegistrationT
{
    private static readonly Dictionary<string, string> OptionOnly = new(StringComparer.Ordinal)
    {
        ["InteractiveUiOutOfProcess-en-US"] = "RelTest -RequireInteractiveUi",
        ["InteractiveUiOutOfProcess-ar-SA"] = "RelTest -RequireInteractiveUi",
        ["InteractiveUiT"] = "superseded: drives the combined Setup tab, which was removed",
        ["ReleasePrivacyScanner"] = "PortChk, on a published package",
        ["WikiCatalogParity"] = "RelTest -WikiXml",
        ["WikiProductionData"] = "RelTest -WikiXml",
        ["WikiNewerEvidenceDelta"] = "RelTest -WikiEvidenceXml",
        ["OfficialCorpusT"] = "RelTest -OfficialPatch",
        ["WikiCorpusT.Fixture"] = "in the default suite as WikiCorpusT",
        ["WikiNotesAudit"] = "needs the Wiki snapshot",
        ["WikiScope_SourceParity"] = "needs the Wiki snapshot",
        ["PatchText_LocalOfficialCorpus"] = "needs the installed patch.yml",
        ["LogDiagReal"] = "needs a real RPCS3.log",
        ["RuntimeContextReal"] = "needs a real RPCS3 installation",
        ["RecSyncLive"] = "needs the network",
        ["NclCorpusAuditT"] = "needs the NCL source archives",
        ["NclCorpusBuilderT"] = "needs the NCL source archives",
        ["NclIdentityCoverageT"] = "needs the NCL source archives",
        ["NclLookupParityT"] = "needs the NCL source archives",
        ["NclSourceDiscoveryT"] = "needs the NCL source archives",
        ["GuestSweepMeasureT"] = "a measurement, not a check",
        ["GenBuildCatalog"] = "a data generator",
        ["GenDiagnosticsKb"] = "a data generator",
        ["GenKnowledge"] = "a data generator",
        ["GenRpcnEvidence"] = "a data generator",
        ["GenWin32Symbols"] = "a data generator",
        ["runner-failure-probe"] = "fails on purpose; RunnerFailureCapture starts it",
        ["AppPat_InstallPathContracts"] = "part of App_Pat",
        ["CanaryRuntimeBinding_Regressions"] = "part of App_Pat",
        ["NclSequentialT"] = "part of NclManagedPatchT",
        ["Rpcs3GameLibraryT"] = "part of ApplicationRuntimeT",
        ["ShippedPineHelper"] = "needs the packaged helper; PineHelperT runs the same checks on the built one",
        ["NclSourceDiscoveryT.Regression"] = "part of UiGate",
        ["RuntimeViewUiT"] = "part of UiGate",
        ["UiGate.RunBusyOverlay"] = "part of UiGate",
        ["UiGate.RunPatchMode"] = "part of UiGate",
        ["UiGate.RunVisualOnly"] = "part of UiGate",
    };

    // Whole files whose cases the default suite starts through one call.
    private static readonly string[] DefaultFiles =
        ["DbConfigLayerT.cs", "WikiNotesParserT.cs", "ReviewFixesT.cs", "CpuEvidenceRuntimeT.cs", "Program.Localization.cs", "Program.SmokeAnalysis.cs"];

    private static readonly string[] OptionFiles =
        ["Program.ExtraModes.cs", "Program.FocusedTraceModes.cs", "Program.NclCorpusAudit.cs", "Program.SecurityClosure.cs", "Program.Wiki.cs"];

    public static void Run()
    {
        var root = Path.Combine(GameLaunchT.FindRepo(), "Tst");
        string Text(string name) => File.ReadAllText(Path.Combine(root, name));

        var router = Split(Text("Program.cs"), "var smokeRoot = ");
        var notes = Split(Text("NoteCases.cs"), "public static void RunAll(");
        var foundation = Split(Text("FoundationCases.cs"), "public static void RunAll(");
        var byDefault = Names(router.After + notes.After + foundation.After);
        foreach (var file in DefaultFiles)
        {
            byDefault.UnionWith(Names(Text(file)));
        }

        var options = Names(router.Before + notes.Before + foundation.Before + string.Concat(OptionFiles.Select(Text)));
        if (byDefault.Count < 100 || options.Count < 60)
        {
            throw new InvalidOperationException($"Suite registration was not read: default={byDefault.Count}, options={options.Count}.");
        }

        var problems = Problems(byDefault, options, OptionOnly);
        if (problems.Count > 0)
        {
            throw new InvalidOperationException("Suite registration failed:" + Environment.NewLine + string.Join(Environment.NewLine, problems));
        }

        // The rule itself: an unlisted option case and a stale entry are both found.
        if (Problems(["A"], ["A", "B"], new() { ["C"] = "gone" }).Count != 2)
        {
            throw new InvalidOperationException("The suite registration rule does not detect a violation.");
        }

        Console.WriteLine($"Suite registration: {byDefault.Count} default case(s), {OptionOnly.Count} reviewed option-only case(s) PASS.");
    }

    private static List<string> Problems(HashSet<string> byDefault, HashSet<string> options, Dictionary<string, string> reviewed) =>
    [
        .. options.Where(name => !byDefault.Contains(name) && !reviewed.ContainsKey(name)).Order(StringComparer.Ordinal)
            .Select(name => $"{name}: only an option starts it; add it to the default suite or list it with a reason."),
        .. reviewed.Keys.Where(name => !options.Contains(name)).Order(StringComparer.Ordinal)
            .Select(name => $"{name}: listed as option-only, but no option starts it."),
    ];

    private static (string Before, string After) Split(string text, string marker)
    {
        var index = text.IndexOf(marker, StringComparison.Ordinal);
        return index < 0
            ? throw new InvalidOperationException($"Suite registration marker was not found: {marker}")
            : (text[..index], text[index..]);
    }

    private static HashSet<string> Names(string text) =>
        CaseName().Matches(text).Select(match => match.Groups["name"].Value).ToHashSet(StringComparer.Ordinal);

    [GeneratedRegex("""RunCase\(\s*(?:nameof\((?<name>[\w.]+)\)|"(?<name>[\w. -]+)")""", RegexOptions.CultureInvariant)]
    private static partial Regex CaseName();
}
