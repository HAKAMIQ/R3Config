using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Text.Json;
using System.Windows.Threading;
using R3Config.Application;
using R3Config.Composition;
using R3Config.Lang;
using R3Config.Mdl;
using R3Config.Svc;
using R3Config.Vm;

namespace R3Config.Tests;

// The modal NCL dialog completes the evidence workflow without closing: it
// forwards the main window's launch / fingerprint / analyze-again commands,
// rebinds to the rebuilt game list and invalidates stale previews. Every case
// drives the real NclImportVm against a real MainVm host and the bundled
// corpus; only the RPCS3 process launcher is replaced. The fixture is the
// owner-reported scenario (Uncharted 2, BCES00509 01.00) with no per-game code.
internal static class NclEvidenceDialogT
{
    private const string Serial = "BCES00509";
    private const string Version = "01.00";
    private const string Hash = "0123456789abcdef0123456789abcdef01234567";
    private const string OtherHash = "fedcba9876543210fedcba9876543210fedcba98";

    public static void Run()
    {
        var root = Path.Combine(
            Path.GetTempPath(),
            "R3Test-NclEvidence-" + Guid.NewGuid().ToString("N"));
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                var dispatcher = Dispatcher.CurrentDispatcher;
                SynchronizationContext.SetSynchronizationContext(
                    new DispatcherSynchronizationContext(dispatcher));
                OwnerScenarioRuntimeOnlyAndStatic(dispatcher, root);
                LaunchRefreshRebindAndPreviewInvalidation(dispatcher, root);
                MissingAndAmbiguousGamesFailClosed(dispatcher, root);
                HostBusyAndBoundIdentityGateTheDialog(dispatcher, root);
                RunningRpcs3GuardsStayIntact(dispatcher, root);
                ExternalDiscoveryListsEveryDefinition(dispatcher, root);
                DetachAndOfficialCanaryRegression(dispatcher, root);
                LaunchVisibilityFollowsMatchingDefinitionsOnly(dispatcher, root);
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        try
        {
            thread.Start();
            thread.Join();
            if (failure is not null)
            {
                throw new InvalidOperationException(failure.Message, failure);
            }

            SourceAndLocalizationContracts();
            Console.WriteLine("NCL dialog evidence workflow PASS.");
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    // ---- scenarios -------------------------------------------------------

    private static void OwnerScenarioRuntimeOnlyAndStatic(
        Dispatcher dispatcher,
        string root)
    {
        using var env = new Env(root, "owner");
        env.Select(Game(null));
        var vm = env.OpenDialog();
        Pump(dispatcher, vm.InitializeAsync());

        Assert(vm.Cheats.Count >= 6 &&
               vm.Cheats.Any(item => item.Name == "Infinite Ammo") &&
               vm.Cheats.Any(item => item.Name == "Max Money"),
            "Discovery must list every matching definition, got " + vm.Cheats.Count + ".");
        var runtimeOnly = vm.Cheats.First(item => item.Name == "Infinite Ammo" && !item.CanConvert);
        Assert(!runtimeOnly.CanConvert,
            "Infinite Ammo (pointer chain) is runtime-dependent and must not be convertible.");

        // Runtime-only selection: say so, offer nothing that implies a fix.
        vm.SelectedCheat = runtimeOnly;
        Pump(dispatcher, vm.CurrentOperation);
        Assert(vm.ShowEvidenceRow && vm.EvidenceHint == UiText.GetText("Patch.Ncl.Evidence.CannotHelp"),
            "A runtime-dependent cheat must show the explicit 'evidence cannot help' message.");
        Assert(vm.ShowEvidenceLaunch && vm.EvidenceLaunchCmd.CanRun(null),
            "Launch depends on matching definitions only, never on CanConvert: runtime-only matches keep it.");
        Assert(!vm.ShowEvidenceCapture && !vm.ShowEvidenceRefresh &&
               !vm.EvidenceCaptureCmd.CanRun(null) && !vm.EvidenceRefreshCmd.CanRun(null),
            "A runtime-dependent cheat must not request capture or refresh.");
        Assert(!env.Main.NeedsNclFingerprint && !env.Main.ShowFingerprintCaptureAction,
            "Fingerprint acquisition must not be offered for a runtime-dependent cheat.");
        Assert(!vm.PreviewCmd.CanRun(null) && !vm.ApplyCmd.CanRun(null),
            "Preview and Apply stay disabled for a runtime-dependent cheat.");

        // Static cheat on a game with no fingerprint and no session.
        var staticCheat = vm.Cheats.FirstOrDefault(item => item.CanConvert && item.VersionProven);
        Assert(staticCheat is not null, "BCES00509 01.00 must contain a statically convertible cheat (Max Money).");
        vm.SelectedCheat = staticCheat;
        Pump(dispatcher, vm.CurrentOperation);
        Assert(vm.ShowEvidenceRow && vm.ShowEvidenceLaunch && vm.ShowEvidenceCapture && !vm.ShowEvidenceRefresh,
            "A static cheat without hash or session must offer launch and fingerprint capture (O2), not refresh.");
        Assert(env.Main.NeedsNclFingerprint && env.Main.ShowFingerprintCaptureAction &&
               !env.Main.NeedsArtemisFingerprint,
            "NCL-only capture availability is its own condition; the Artemis panel rule stays unchanged.");
        Assert(vm.EvidenceLaunchCmd.CanRun(null) && vm.EvidenceCaptureCmd.CanRun(null),
            "Launch and capture must be runnable from inside the dialog.");
        Assert(!vm.PreviewCmd.CanRun(null),
            "Offering evidence must not enable Preview: eligibility still needs a session.");

        // Selecting the runtime-only cheat again withdraws the capture demand.
        vm.SelectedCheat = runtimeOnly;
        Pump(dispatcher, vm.CurrentOperation);
        Assert(!env.Main.NeedsNclFingerprint,
            "Switching to a runtime-only cheat must withdraw the capture demand.");

        // Launch goes through the existing command and the injected launcher.
        vm.SelectedCheat = staticCheat;
        Pump(dispatcher, vm.CurrentOperation);
        vm.EvidenceLaunchCmd.Execute(null);
        Assert(env.Launches.Count == 1 && env.Launches[0].Game.Serial == Serial,
            "The dialog launch must use the existing LaunchGameCmd path exactly once.");
        Assert(!vm.ShowEvidenceLaunch && vm.ShowEvidenceRefresh,
            "After a started launch the dialog must offer analyze-again instead of a second launch.");
        vm.Detach();
    }

    private static void LaunchRefreshRebindAndPreviewInvalidation(
        Dispatcher dispatcher,
        string root)
    {
        using var env = new Env(root, "rebind");
        env.Select(Game(null));
        var vm = env.OpenDialog();
        Pump(dispatcher, vm.InitializeAsync());
        var staticCheat = vm.Cheats.First(item => item.CanConvert && item.VersionProven);
        vm.SelectedCheat = staticCheat;
        Pump(dispatcher, vm.CurrentOperation);
        Assert(vm.RunKeys.Count == 0 && vm.EligibleRunKeys.Count == 0,
            "Before any evidence the dialog has no run key.");

        // The user launched, played, closed RPCS3 and analyzed again: the game
        // list was rebuilt with a new descriptor and a session exists now.
        env.WriteLog(SessionLog(Serial, Hash));
        env.Rebuild(Game(Hash));
        Pump(dispatcher, vm.CurrentOperation);
        Assert(vm.RunKeys.Count == 1 && vm.RunKeys[0].EndsWith(Hash, StringComparison.OrdinalIgnoreCase),
            "The dialog must rebind to the rebuilt descriptor and rebuild its run keys.");
        Assert(vm.SelectedCheat?.Name == staticCheat.Name,
            "The selected cheat must survive the rebuild.");
        Assert(vm.EligibleRunKeys.Count == 1 && vm.SelectedRunKey is not null,
            "The new session must make the static cheat eligible: " + vm.RunKeyHint);
        Assert(!vm.ShowEvidenceCapture && vm.ShowEvidenceLaunch &&
               vm.EvidenceHint != UiText.GetText("Patch.Ncl.Evidence.Needed"),
            "Once a usable session exists capture and the evidence request go away, launch stays.");
        Assert(vm.PreviewCmd.CanRun(null),
            "Preview must become available after evidence is acquired inside the dialog.");

        Pump(dispatcher, RunPreview(vm));
        Assert(vm.HasPreview,
            "Preview of the static cheat must succeed with the new evidence: " + vm.PreviewStatus);

        // Identity or evidence changed again: the old preview must not survive.
        env.WriteLog(SessionLog(Serial, OtherHash));
        env.Rebuild(Game(OtherHash));
        Pump(dispatcher, vm.CurrentOperation);
        Assert(!vm.HasPreview && !vm.ApplyCmd.CanRun(null),
            "A changed fingerprint must invalidate the stale Preview and Apply.");
        Assert(vm.RunKeys.Count == 1 && vm.RunKeys[0].EndsWith(OtherHash, StringComparison.OrdinalIgnoreCase),
            "Run keys must follow the new identity.");
        vm.Detach();
    }

    private static void MissingAndAmbiguousGamesFailClosed(
        Dispatcher dispatcher,
        string root)
    {
        using var env = new Env(root, "missing");
        env.Select(Game(Hash));
        env.WriteLog(SessionLog(Serial, Hash));
        var vm = env.OpenDialog();
        Pump(dispatcher, vm.InitializeAsync());
        vm.SelectedCheat = vm.Cheats.First(item => item.CanConvert && item.VersionProven);
        Pump(dispatcher, vm.CurrentOperation);
        Assert(vm.PreviewCmd.CanRun(null), "Fixture must be previewable before the game disappears.");
        Pump(dispatcher, RunPreview(vm));
        Assert(vm.HasPreview, "Fixture must hold a preview: " + vm.PreviewStatus);

        // Ambiguous: two entries with the same identity are never guessed.
        env.Rebuild(Game(Hash), Game(Hash));
        Pump(dispatcher, vm.CurrentOperation);
        Assert(!vm.HasPreview && !vm.PreviewCmd.CanRun(null) && !vm.ApplyCmd.CanRun(null),
            "An ambiguous game identity must block Preview and Apply.");
        Assert(vm.ShowEvidenceRow && vm.EvidenceHint == UiText.GetText("Patch.Ncl.Evidence.GameMissing"),
            "An unresolved game must be reported, not hidden.");
        Assert(!vm.EvidenceLaunchCmd.CanRun(null) && !vm.EvidenceCaptureCmd.CanRun(null),
            "No evidence command may act on an unresolved game.");

        // Missing: the game is gone from the list altogether.
        env.Rebuild();
        Pump(dispatcher, vm.CurrentOperation);
        Assert(vm.EligibleRunKeys.Count == 0 && !vm.PreviewCmd.CanRun(null),
            "A missing game must clear eligibility.");

        // Back again: the dialog recovers by validated identity.
        env.Rebuild(Game(Hash));
        Pump(dispatcher, vm.CurrentOperation);
        Assert(vm.EligibleRunKeys.Count == 1 && vm.PreviewCmd.CanRun(null) &&
               vm.EvidenceHint != UiText.GetText("Patch.Ncl.Evidence.GameMissing"),
            "When the game returns the dialog must rebind and measure again.");
        vm.Detach();
    }

    private static void HostBusyAndBoundIdentityGateTheDialog(
        Dispatcher dispatcher,
        string root)
    {
        using var env = new Env(root, "busy");
        env.Select(Game(null));
        var vm = env.OpenDialog();
        Pump(dispatcher, vm.InitializeAsync());
        vm.SelectedCheat = vm.Cheats.First(item => item.CanConvert && item.VersionProven);
        Pump(dispatcher, vm.CurrentOperation);
        Assert(vm.CloseCmd.CanRun(null) && vm.EvidenceLaunchCmd.CanRun(null),
            "Fixture: dialog idle, evidence commands runnable.");

        // Analysis or capture running in the main window freezes the dialog.
        env.SetMainBusy(busy: true);
        Assert(vm.IsBusy && !vm.CanEdit && !vm.CloseCmd.CanRun(null) &&
               !vm.EvidenceLaunchCmd.CanRun(null) && !vm.EvidenceCaptureCmd.CanRun(null) &&
               !vm.PreviewCmd.CanRun(null),
            "Host analysis must freeze selection, close and evidence commands.");
        env.SetMainBusy(busy: false);
        Assert(!vm.IsBusy && vm.CloseCmd.CanRun(null) && vm.EvidenceLaunchCmd.CanRun(null),
            "The dialog must recover when the host is idle again.");

        env.SetCaptureRunning(true);
        Assert(vm.IsBusy && !vm.CloseCmd.CanRun(null),
            "A running fingerprint capture must keep the dialog from closing.");
        env.SetCaptureRunning(false);

        // The host commands act on the selected game: another selection must
        // not let the dialog launch the wrong game.
        env.SelectWithoutReload(Game(null, serial: "BLUS00001", title: "Other"));
        Assert(!vm.EvidenceLaunchCmd.CanRun(null) && !vm.EvidenceCaptureCmd.CanRun(null),
            "Commands must stay disabled while the host selection is another game.");
        env.SelectWithoutReload(Game(null));
        Assert(vm.EvidenceLaunchCmd.CanRun(null),
            "Commands return once the selection matches the dialog game again.");
        vm.Detach();
    }

    private static void RunningRpcs3GuardsStayIntact(
        Dispatcher dispatcher,
        string root)
    {
        using var env = new Env(root, "running");
        env.Select(Game(Hash));
        env.WriteLog(SessionLog(Serial, Hash));
        var vm = env.OpenDialog();
        Pump(dispatcher, vm.InitializeAsync());
        vm.SelectedCheat = vm.Cheats.First(item => item.CanConvert && item.VersionProven);
        Pump(dispatcher, vm.CurrentOperation);
        Pump(dispatcher, RunPreview(vm));
        Assert(vm.HasPreview, "Fixture must hold a preview: " + vm.PreviewStatus);

        env.Running = true;
        env.NotifyHostState();
        Assert(!vm.HasPreview && !vm.ApplyCmd.CanRun(null),
            "RPCS3 starting must invalidate the preview and keep Apply blocked.");
        Assert(!vm.EvidenceLaunchCmd.CanRun(null),
            "A second launch must be blocked while RPCS3 is running.");
        vm.Detach();
    }

    private static void ExternalDiscoveryListsEveryDefinition(
        Dispatcher dispatcher,
        string root)
    {
        using var env = new Env(root, "external");
        env.Select(Game(Hash));
        env.WriteLog(SessionLog(Serial, Hash));
        var file = Path.Combine(root, "external", "Uncharted 2 Among Thieves BCAS20097 BCES00509 01.00.ncl");
        File.WriteAllText(file, BundledNclText());

        var vm = env.OpenDialog(pickFile: () => file);
        Pump(dispatcher, vm.InitializeAsync());
        vm.SelectedSource = vm.Sources.Single(item => item.IsExternal);
        vm.PickCmd.Execute(null);
        vm.SelectedDialect = vm.Dialects.Single(item => item.Value == NclDialect.ArtemisPs3);
        Pump(dispatcher, vm.CurrentOperation);

        Assert(vm.Cheats.Count == 7,
            "External discovery must list every definition of the file, got " + vm.Cheats.Count +
            " [" + vm.InspectionStatus + " | " + vm.Details + " | " + vm.FilePath + " | ext=" + vm.IsExternalSource + "].");
        var bundled = env.OpenDialog();
        Pump(dispatcher, bundled.InitializeAsync());
        var bundledPairs = bundled.Cheats.Select(item => (item.Name, item.CanConvert)).ToHashSet();
        Assert(vm.Cheats.All(item => bundledPairs.Contains((item.Name, item.CanConvert))),
            "Bundled and external discovery must agree on names and eligibility.");
        bundled.Detach();

        var runtimeOnly = vm.Cheats.First(item => item.Name == "Infinite Ammo");
        Assert(!runtimeOnly.CanConvert && runtimeOnly.Status == NclVerifyStat.RuntimeEvidenceRequired,
            "An external runtime-dependent cheat is listed with its real status.");
        vm.SelectedCheat = runtimeOnly;
        Pump(dispatcher, vm.CurrentOperation);
        Assert(!vm.PreviewCmd.CanRun(null) && vm.EligibleRunKeys.Count == 0 &&
               vm.EvidenceHint == UiText.GetText("Patch.Ncl.Evidence.CannotHelp"),
            "A listed but unconvertible external cheat can never reach Preview.");

        var convertible = vm.Cheats.First(item => item.CanConvert && item.VersionProven);
        vm.SelectedCheat = convertible;
        Pump(dispatcher, vm.CurrentOperation);
        Assert(vm.EligibleRunKeys.Count == 1 && vm.PreviewCmd.CanRun(null),
            "The convertible external cheat must still reach Preview: " + vm.RunKeyHint);

        // Fail-closed at the use-case layer even if the UI were bypassed.
        var cases = AppComposition.Build();
        var useCase = new NclManagedPatchUseCase(
            new BundledCheatPatchService(),
            cases.PatchMutation,
            CorpusPath());
        var target = new NclPpuConversionTarget(
            "PPU-" + Hash, runtimeOnly.Name, "t", Serial, Version, null, null);
        var forced = useCase.Prepare(
            new NclPpuConversionFileRequest(
                file,
                Rpcs3LogLocator.PlainLogPaths(env.Install)[0],
                NclDialect.ArtemisPs3,
                runtimeOnly.Index,
                target),
            env.Install);
        Assert(!forced.IsOk,
            "Prepare must reject a runtime-dependent external cheat.");

        // A file with only unconvertible definitions is still listed.
        var onlyRuntime = Path.Combine(root, "external", "runtime", "Uncharted 2 Among Thieves BCAS20097 BCES00509 01.00.ncl");
        Directory.CreateDirectory(Path.GetDirectoryName(onlyRuntime)!);
        File.WriteAllText(onlyRuntime, RuntimeOnlyNclText());
        var second = env.OpenDialog(pickFile: () => onlyRuntime);
        Pump(dispatcher, second.InitializeAsync());
        second.SelectedSource = second.Sources.Single(item => item.IsExternal);
        second.PickCmd.Execute(null);
        second.SelectedDialect = second.Dialects.Single(item => item.Value == NclDialect.ArtemisPs3);
        Pump(dispatcher, second.CurrentOperation);
        Assert(second.Cheats.Count > 0 && second.Cheats.All(item => !item.CanConvert) &&
               !second.PreviewCmd.CanRun(null) && second.ShowEvidenceLaunch && second.EvidenceLaunchCmd.CanRun(null),
            "A runtime-only external file must list its definitions and enable nothing. [" +
            second.Cheats.Count + " | " + second.InspectionStatus + " | " + second.PreviewCmd.CanRun(null) + "]");
        second.Detach();
        vm.Detach();
    }

    private static void DetachAndOfficialCanaryRegression(
        Dispatcher dispatcher,
        string root)
    {
        using var env = new Env(root, "detach");
        env.Select(Game(null));

        // Without a dialog the Official/Canary capture rules are untouched.
        Assert(!env.Main.NeedsNclFingerprint,
            "NCL capture demand must not exist while no dialog is open.");
        var before = env.Main.ShowFingerprintCaptureAction;
        var vm = env.OpenDialog();
        Pump(dispatcher, vm.InitializeAsync());
        vm.SelectedCheat = vm.Cheats.First(item => item.CanConvert && item.VersionProven);
        Pump(dispatcher, vm.CurrentOperation);
        Assert(env.Main.NeedsNclFingerprint, "Fixture: demand present while the dialog needs evidence.");
        vm.Detach();
        Assert(!env.Main.NeedsNclFingerprint && env.Main.ShowFingerprintCaptureAction == before,
            "Closing the dialog must withdraw the demand and restore the previous capture rules.");

        // After Detach a late host event must not touch the dialog.
        var keys = vm.RunKeys;
        env.Rebuild(Game(Hash));
        Assert(ReferenceEquals(keys, vm.RunKeys),
            "A detached dialog must ignore later host events.");

        // A game that already has a hash never gets NCL capture.
        env.Select(Game(Hash));
        var withHash = env.OpenDialog();
        Pump(dispatcher, withHash.InitializeAsync());
        withHash.SelectedCheat = withHash.Cheats.First(item => item.CanConvert && item.VersionProven);
        Pump(dispatcher, withHash.CurrentOperation);
        Assert(!env.Main.NeedsNclFingerprint,
            "A game with a known fingerprint must never get NCL fingerprint capture.");
        withHash.Detach();
    }

    // Owner regression: Turbo: Super Stunt Squad (BLUS31171 01.00) has no NCL
    // definition; the NCL dialog must not offer launch there. No per-game code:
    // the same rule is exercised with a wrong version, a wrong external target
    // and a source change.
    private static void LaunchVisibilityFollowsMatchingDefinitionsOnly(
        Dispatcher dispatcher,
        string root)
    {
        using var env = new Env(root, "visibility");

        // No matching definition at all (BLUS31171).
        env.Select(Game(null, "BLUS31171", "Turbo: Super Stunt Squad"));
        var none = env.OpenDialog();
        Pump(dispatcher, none.InitializeAsync());
        Assert(none.Cheats.Count == 0 && !none.ShowEvidenceRow && !none.ShowEvidenceLaunch &&
               !none.ShowEvidenceCapture && !none.ShowEvidenceRefresh &&
               !none.EvidenceLaunchCmd.CanRun(null) && !none.EvidenceCaptureCmd.CanRun(null) &&
               !none.EvidenceRefreshCmd.CanRun(null),
            "BLUS31171: no NCL match must mean no NCL launch, capture or refresh control.");
        Assert(!env.Main.NeedsNclFingerprint && !env.Main.ShowFingerprintCaptureAction,
            "BLUS31171: no NCL demand may leak into the main window capture rules.");
        none.Detach();

        // Right serial, other version: discovery lists the same-serial
        // definitions with the mismatch badge, so launch is offered, but
        // nothing about them is convertible or applicable.
        env.Select(Game(null, version: "09.99"));
        var wrongVersion = env.OpenDialog();
        Pump(dispatcher, wrongVersion.InitializeAsync());
        Assert(wrongVersion.Cheats.Count > 0 && wrongVersion.Cheats.All(item => item.IsVersionMismatch && !item.CanConvert),
            "Fixture: only same-serial other-version definitions are listed, all marked and non-convertible.");
        Assert(wrongVersion.ShowEvidenceLaunch && wrongVersion.EvidenceLaunchCmd.CanRun(null),
            "A same-serial other-version definition is a game-driven discovery result: launch is offered.");
        wrongVersion.SelectedCheat = wrongVersion.Cheats.First();
        Pump(dispatcher, wrongVersion.CurrentOperation);
        Assert(!wrongVersion.PreviewCmd.CanRun(null) && !wrongVersion.ApplyCmd.CanRun(null) &&
               wrongVersion.EligibleRunKeys.Count == 0 && !wrongVersion.ShowEvidenceCapture,
            "Launch for an other-version definition never authorizes conversion, preview, apply or capture.");
        wrongVersion.Detach();

        // Source changes: external with a wrong target, then the matching file.
        env.Select(Game(Hash));
        env.WriteLog(SessionLog(Serial, Hash));
        var wrongFile = Path.Combine(root, "visibility", "wrong", "Uncharted 2 Among Thieves BCAS20097 BCES00509 01.00.ncl");
        Directory.CreateDirectory(Path.GetDirectoryName(wrongFile)!);
        File.WriteAllText(wrongFile, BundledNclText());
        var rightFile = wrongFile;
        var pick = wrongFile;
        var vm = env.OpenDialog(pickFile: () => pick);
        Pump(dispatcher, vm.InitializeAsync());
        Assert(vm.ShowEvidenceLaunch && vm.EvidenceLaunchCmd.CanRun(null),
            "Known fingerprint with matching bundled cheats: launch stays available.");

        vm.SelectedSource = vm.Sources.Single(item => item.IsExternal);
        Assert(vm.Cheats.Count == 0 && !vm.ShowEvidenceLaunch && !vm.ShowEvidenceRow,
            "Switching to an uninspected external source removes the launch control.");

        vm.PickCmd.Execute(null);
        vm.SelectedDialect = vm.Dialects.Single(item => item.Value == NclDialect.ArtemisPs3);
        Pump(dispatcher, vm.CurrentOperation);
        Assert(vm.Cheats.Count > 0 && vm.ShowEvidenceLaunch,
            "Inspecting an external file with matching definitions brings the launch control back.");

        // The same file against a game it does not declare: nothing matches.
        env.Select(Game(Hash, "BLUS31171", "Turbo: Super Stunt Squad"));
        var other = env.OpenDialog(pickFile: () => rightFile);
        Pump(dispatcher, other.InitializeAsync());
        other.SelectedSource = other.Sources.Single(item => item.IsExternal);
        other.PickCmd.Execute(null);
        other.SelectedDialect = other.Dialects.Single(item => item.Value == NclDialect.ArtemisPs3);
        Pump(dispatcher, other.CurrentOperation);
        Assert(other.Cheats.Count == 0 && !other.ShowEvidenceLaunch && !other.EvidenceLaunchCmd.CanRun(null),
            "An external file declared for another game must not create a launch control.");
        other.Detach();
        vm.Detach();

        // Launch guards stay: RPCS3 running or no install entry.
        env.Select(Game(Hash));
        var guarded = env.OpenDialog();
        Pump(dispatcher, guarded.InitializeAsync());
        env.Running = true;
        env.NotifyHostState();
        Assert(guarded.ShowEvidenceRow && !guarded.EvidenceLaunchCmd.CanRun(null) && guarded.ShowEvidenceRefresh,
            "While RPCS3 runs launch is blocked and analyze-again is offered.");
        guarded.Detach();
    }

    // ---- contracts ---------------------------------------------------------

    private static void SourceAndLocalizationContracts()
    {
        var repo = FindRepo();
        string Read(params string[] parts) =>
            File.ReadAllText(Path.Combine([repo, .. parts]));

        var sh = Read("App", "Vm", "Main.Sh.cs");
        var finallyAt = sh.IndexOf(
            "IsBusy = false;",
            sh.IndexOf("private async Task DoAsync", StringComparison.Ordinal),
            StringComparison.Ordinal);
        Assert(finallyAt > 0 &&
               sh.IndexOf("RaiseNclEvidenceRefreshed();", finallyAt, StringComparison.Ordinal) > finallyAt,
            "DoAsync must notify the NCL dialog after the game list was rebuilt and the busy flag released.");
        Assert(Read("App", "Vm", "Main.Ncl.cs").Contains("viewModel.Detach();", StringComparison.Ordinal),
            "The dialog host must detach the view model when the modal dialog ends.");

        var vmSource = Read("App", "Vm", "NclImportVm.cs");
        foreach (var forbidden in new[] { "Process.Start", "LaunchGame(", "RunFingerprintCapture", "RefreshHashEvidence" })
        {
            Assert(!vmSource.Contains(forbidden, StringComparison.Ordinal),
                "The dialog must reuse the host commands, not duplicate '" + forbidden + "'.");
        }

        var xaml = Read("App", "View", "NclImportDlg.xaml");
        foreach (var binding in new[] { "{Binding EvidenceLaunchCmd}", "{Binding EvidenceCaptureCmd}", "{Binding EvidenceRefreshCmd}" })
        {
            Assert(xaml.Split(binding).Length == 2,
                "The dialog must bind '" + binding + "' exactly once.");
        }

        var en = JsonSerializer.Deserialize<Dictionary<string, string>>(Read("App", "Lang", "en-US.json"))!;
        var ar = JsonSerializer.Deserialize<Dictionary<string, string>>(Read("App", "Lang", "ar-SA.json"))!;
        foreach (var key in new[]
                 {
                     "Patch.Ncl.Evidence.Title", "Patch.Ncl.Evidence.Needed", "Patch.Ncl.Evidence.Capture",
                     "Patch.Ncl.Evidence.CannotHelp", "Patch.Ncl.Evidence.GameMissing"
                 })
        {
            Assert(en.TryGetValue(key, out var english) && ar.TryGetValue(key, out var arabic) &&
                   !string.IsNullOrWhiteSpace(english) && !string.IsNullOrWhiteSpace(arabic) &&
                   english != arabic && arabic.Any(ch => ch >= '؀' && ch <= 'ۿ') &&
                   !english.Any(ch => ch >= '؀' && ch <= 'ۿ'),
                "The evidence key '" + key + "' must exist in English and Arabic.");
        }
    }

    // ---- helpers ---------------------------------------------------------

    internal static Rpcs3GameDescriptor Game(
        string? hash,
        string serial = Serial,
        string title = "Uncharted 2: Among Thieves",
        string version = Version)
    {
        return new Rpcs3GameDescriptor(
            serial,
            title,
            string.Empty,
            version,
            null,
            null,
            AuthPpu: hash is null ? null : [hash]);
    }

    internal static string SessionLog(string serial, string hash) =>
        "X SYS: Serial: " + serial + "\n" +
        "X ppu_loader: ** Segment: p_type=0x1, p_vaddr=0x10000, p_filesz=0x10000000, p_memsz=0x10000000, flags=0x400005\n" +
        "X ppu_loader: PPU executable hash: PPU-" + hash + "\n";

    private static Task RunPreview(NclImportVm vm)
    {
        vm.PreviewCmd.Execute(null);
        return vm.CurrentOperation;
    }

    internal static void Pump(Dispatcher dispatcher, Task task)
    {
        if (!task.IsCompleted)
        {
            // Below Normal: whatever awaited the task on this dispatcher, such as
            // a command that becomes available again, runs before the frame ends.
            var frame = new DispatcherFrame();
            _ = task.ContinueWith(
                _ => dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => frame.Continue = false)),
                TaskScheduler.Default);
            Dispatcher.PushFrame(frame);
        }

        task.GetAwaiter().GetResult();
    }

    internal static string CorpusPath() =>
        Path.Combine(FindRepo(), "App", "Data", "ncl.zip");

    private static string BundledNclText()
    {
        using var zip = ZipFile.OpenRead(CorpusPath());
        var entry = zip.Entries.First(item =>
            item.FullName.EndsWith(Serial + " " + Version + ".ncl", StringComparison.OrdinalIgnoreCase));
        using var reader = new StreamReader(entry.Open());
        return reader.ReadToEnd();
    }

    // The fixture's runtime-dependent definitions only, so no static cheat
    // remains in the file.
    private static string RuntimeOnlyNclText()
    {
        var text = BundledNclText();
        var blocks = text.Replace("\r\n", "\n").Split("\n#\n");
        var header = blocks[0];
        var kept = blocks
            .Skip(1)
            .Where(block => block.Contains("Infinite Ammo", StringComparison.Ordinal) ||
                            block.Contains("Infinite Grenade", StringComparison.Ordinal))
            .ToArray();
        return header + "\n#\n" + string.Join("\n#\n", kept) + "\n";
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

    internal sealed class Env : IDisposable
    {
        private readonly INclEvidenceHost _host;

        public Env(string root, string name)
        {
            var dir = Path.Combine(root, name);
            var data = Path.Combine(dir, "rpcs3");
            Directory.CreateDirectory(Path.Combine(data, "config"));
            Directory.CreateDirectory(Path.Combine(data, "patches"));
            var exe = Path.Combine(data, "rpcs3.exe");
            File.WriteAllBytes(exe, []);
            Install = Rpcs3InstallService.FromExe(exe);

            var settings = new SetSvc(Path.Combine(dir, "settings", "settings.json"));
            var cases = AppComposition.Build(new Rpcs3MutationGuard(() => Running));
            cases = cases with
            {
                NclManagedPatch = new NclManagedPatchUseCase(
                    new BundledCheatPatchService(),
                    cases.PatchMutation,
                    CorpusPath())
            };
            Flow = new AppFlow(cases);
            Main = new MainVm(
                new AppRuntimeServices(Flow, settings),
                isRpcs3Running: () => Running,
                confirm: (_, _) => true,
                launchGame: (install, game) =>
                {
                    Launches.Add((install, game));
                    if (LaunchStartsProcess)
                    {
                        Running = true;
                    }

                    return new GameLaunchResult(
                        true,
                        GameLaunchError.None,
                        "%RPCS3_GAMEID%:" + game.Serial,
                        ProcessId: 4242);
                },
                info: (_, _) => { });
            Set("_install", Install);
            Set("_exePath", Install.ExePath);
            Main.LoadR3Ui();
            _host = (INclEvidenceHost)typeof(MainVm)
                .GetMethod("CreateNclEvidenceHost", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(Main, null)!;
        }

        public MainVm Main { get; }

        public AppFlow Flow { get; }

        public Rpcs3InstallDescriptor Install { get; }

        public bool Running { get; set; }

        // A launch that really starts a process: RPCS3 is running afterwards.
        public bool LaunchStartsProcess { get; set; }

        public List<(Rpcs3InstallDescriptor Install, Rpcs3GameDescriptor Game)> Launches { get; } = [];

        public NclImportVm OpenDialog(
            Func<string?>? pickFile = null,
            TimeSpan? liveInterval = null,
            TimeSpan? liveTimeout = null)
        {
            var game = Main.GameList.SelGame!.Game;
            return new NclImportVm(
                Flow,
                Install,
                game,
                game.Title,
                [],
                () => Running,
                (_, _) => false,
                pickFile ?? (() => null),
                _host,
                liveInterval,
                liveTimeout);
        }

        public void Select(Rpcs3GameDescriptor game)
        {
            var item = Item(game);
            Main.GameList.Load([item]);
            Main.GameList.SelGame = item;
        }

        // Selection change only, as the user clicking another game would do.
        public void SelectWithoutReload(Rpcs3GameDescriptor game)
        {
            Main.GameList.SelGame = Item(game);
        }

        // What DoAsync does after analysis: a new list, then the notification.
        public void Rebuild(params Rpcs3GameDescriptor[] games)
        {
            var items = games.Select(Item).ToArray();
            Main.GameList.Load(items);
            Main.GameList.SelGame = items.FirstOrDefault();
            Call("RaiseNclEvidenceRefreshed");
        }

        // The same path production takes when RPCS3 starts or stops.
        public void NotifyHostState() => Main.LoadR3Ui();

        public void SetStartedUtc(DateTime? started) => Main.Rpcs3StartedUtc = () => started;

        public void SetMainBusy(bool busy)
        {
            typeof(MainVm).GetProperty("IsBusy")!.SetValue(Main, busy);
        }

        public void SetCaptureRunning(bool running)
        {
            typeof(MainVm).GetProperty("IsFingerprintCaptureRunning")!.SetValue(Main, running);
        }

        public void WriteLog(string text)
        {
            var path = Rpcs3LogLocator.PlainLogPaths(Install)[0];
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, text);
        }

        public void Dispose() => Main.Dispose();

        private static GameVm Item(Rpcs3GameDescriptor game) =>
            new(
                game,
                null,
                new RecSum(game.Serial, 0, 0, 0, 0, 0, 0, []),
                game.Serial,
                game.Title,
                true);

        private void Set(string field, object value) =>
            typeof(MainVm)
                .GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(Main, value);

        private void Call(string method) =>
            typeof(MainVm)
                .GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(Main, null);
    }
}
