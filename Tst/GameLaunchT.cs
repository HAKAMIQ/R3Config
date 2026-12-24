using System.IO;
using System.Reflection;
using R3Config.Application;
using R3Config.Composition;
using R3Config.Lang;
using R3Config.Mdl;
using R3Config.Svc;
using R3Config.Svc.Discovery;
using R3Config.Vm;

namespace R3Config.Tests;

// Shared readiness panel: normal game launch (LaunchGameCmd) and hash
// re-analysis (HashRefreshCmd). Command eligibility stays independent of hash
// evidence; the panel is offered when the executable hash is unknown or when
// NCL still lacks a current session of the game. Launch stays separate from
// fingerprint capture and keeps the RPCS3-running mutation guards intact.
internal static class GameLaunchT
{
    private const string Serial = "BLUS97001";
    private const string Version = "01.00";
    private const string Hash = "0123456789abcdef0123456789abcdef01234567";

    public static void Run()
    {
        var root = Path.Combine(
            Path.GetTempPath(),
            "R3Test-GameLaunch-" + Guid.NewGuid().ToString("N"));
        try
        {
            KnownHashLaunchesSelectedGame(root);
            UnknownHashLaunchKeepsCaptureSeparate(root);
            MissingSelectionDoesNotLaunch(root);
            InvalidInstallDoesNotLaunch(root);
            RunningRpcs3BlocksDuplicateLaunch(root);
            PendingCheatActivationIsConfirmedBeforeLaunch(root);
            DirectLaunchArguments(root);
            DiscoveryHostUsesTheSameChecks(root);
            PlayAndTheQuestionAfterAChange(root);
            LaunchLivesOnlyInsideTheNclDialog();
            NclHintsDistinguishMissingSession();
            Console.WriteLine("Integrated game launch from the cheat workflow PASS.");
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    private static void KnownHashLaunchesSelectedGame(string root)
    {
        using var env = new Env(root, "known");
        env.Select(withHash: true);

        Assert(!env.Main.NeedsHashEvidence &&
               env.Main.LaunchGameCmd.CanRun(null),
            "A known PPU hash must not hide or disable the normal game launch.");

        env.Main.LaunchGameCmd.Execute(null);

        Assert(env.Launches.Count == 1 &&
               env.Launches[0].Install.ExePath == env.Install.ExePath &&
               env.Launches[0].Game.Serial == Serial,
            "Launch must pass the analyzed RPCS3 install and the selected game to the launch service.");
        Assert(env.Main.RunUi &&
               !env.Main.CanMut &&
               !env.Main.ChtOn.CanRun(null) &&
               !env.Main.ApplyCmd.CanRun(null),
            "After launch every mutation guard must treat RPCS3 as running.");
        Assert(!env.Main.LaunchGameCmd.CanRun(null) &&
               !env.Main.FingerprintCaptureCmd.CanRun(null),
            "A second launch or a fingerprint capture must be blocked while the launched RPCS3 runs.");
        Assert(env.Infos.Count == 0,
            "A successful launch must not show an error dialog.");

        env.Running = false;
        env.Main.LoadR3Ui();
        Assert(!env.Main.RunUi &&
               env.Main.LaunchGameCmd.CanRun(null),
            "When RPCS3 has closed, refreshing the running state must re-enable launch.");
    }

    private static void UnknownHashLaunchKeepsCaptureSeparate(string root)
    {
        using var env = new Env(root, "unknown");
        env.Select(withHash: false);

        var captureBefore = env.Main.FingerprintCaptureCmd.CanRun(null);
        var showCaptureBefore = env.Main.ShowFingerprintCaptureAction;

        Assert(env.Main.NeedsHashEvidence &&
               env.Main.LaunchGameCmd.CanRun(null),
            "An unknown PPU hash must still allow the normal game launch.");

        env.Main.LaunchGameCmd.Execute(null);
        Assert(env.Launches.Count == 1 &&
               env.Main.NeedsHashEvidence,
            "A normal launch must not record or fake hash evidence.");

        env.Running = false;
        env.Main.LoadR3Ui();
        Assert(env.Main.FingerprintCaptureCmd.CanRun(null) == captureBefore &&
               env.Main.ShowFingerprintCaptureAction == showCaptureBefore,
            "The automatic hash-capture workflow must be unchanged by a normal launch.");
    }

    private static void MissingSelectionDoesNotLaunch(string root)
    {
        using var env = new Env(root, "no-selection");

        Assert(env.Main.GameList.SelGame is null &&
               !env.Main.LaunchGameCmd.CanRun(null),
            "Without a selected game launch must be disabled.");

        env.Main.LaunchGameCmd.Execute(null);
        Assert(env.Launches.Count == 0 && !env.Main.RunUi,
            "Executing launch without a selected game must not start RPCS3.");

        env.Select(withHash: true, inRpcs3: false);
        Assert(!env.Main.LaunchGameCmd.CanRun(null),
            "A game that RPCS3 does not list must not be launched.");
    }

    private static void InvalidInstallDoesNotLaunch(string root)
    {
        using var env = new Env(root, "invalid-install");
        env.Select(withHash: true);
        File.Delete(env.Install.ExePath);

        Assert(!env.Main.LaunchGameCmd.CanRun(null),
            "A missing rpcs3.exe must disable launch.");
        env.Main.LaunchGameCmd.Execute(null);
        Assert(env.Launches.Count == 0,
            "A missing rpcs3.exe must never reach the launch service.");

        var useCase = new GameLaunchUseCase(
            new Rpcs3BootPathResolver(),
            new ThrowingLauncher());
        var missing = useCase.Launch(
            env.Install,
            env.Main.GameList.SelGame!.Game);
        Assert(!missing.Started &&
               missing.Error == GameLaunchError.Rpcs3Missing,
            "The launch service must refuse an installation without rpcs3.exe.");

        File.WriteAllBytes(env.Install.ExePath, []);
        env.Result = new GameLaunchResult(
            false,
            GameLaunchError.GameIdentityMissing,
            Detail: "bad/id");
        env.Main.LaunchGameCmd.Execute(null);
        Assert(!env.Main.RunUi &&
               env.Infos.Count == 1 &&
               env.Infos[0].Contains("bad/id", StringComparison.Ordinal),
            "A rejected Game ID must be reported and must not lock the UI as running.");
    }

    private static void RunningRpcs3BlocksDuplicateLaunch(string root)
    {
        using var env = new Env(root, "running");
        env.Select(withHash: true);

        env.Running = true;
        env.Main.LoadR3Ui();
        Assert(env.Main.RunUi &&
               !env.Main.LaunchGameCmd.CanRun(null) &&
               !env.Main.ChtOn.CanRun(null),
            "A running RPCS3 must disable launch and keep cheat mutation blocked.");

        // RPCS3 started after the last refresh: the launch path re-checks.
        env.Running = false;
        env.Main.LoadR3Ui();
        env.Running = true;
        env.Main.LaunchGameCmd.Execute(null);
        Assert(env.Launches.Count == 0 &&
               env.Main.RunUi &&
               env.Infos.Count == 1 &&
               env.Infos[0] == UiText.GetText("PatchReadiness.PlayAlreadyRunning"),
            "An RPCS3 process detected at launch time must block a duplicate emulator launch.");
    }

    private static void PendingCheatActivationIsConfirmedBeforeLaunch(string root)
    {
        using var env = new Env(root, "pending-cheat");
        env.Select(withHash: true);

        env.Main.Preview.Load([CheatMatch()]);
        env.Main.Preview.ChtItems.Single().IsSel = true;
        Assert(env.Main.Preview.SelChtOn,
            "The fixture must leave one selected cheat waiting for Enable.");

        env.Confirm = false;
        env.Main.LaunchGameCmd.Execute(null);
        Assert(env.Confirms == 1 &&
               env.Launches.Count == 0 &&
               !env.Main.RunUi,
            "Selected but not enabled cheats must be confirmed before launch; cancelling must not start RPCS3.");

        env.Confirm = true;
        env.Main.LaunchGameCmd.Execute(null);
        Assert(env.Confirms == 2 &&
               env.Launches.Count == 1,
            "After explicit confirmation the launch proceeds.");

        env.Running = false;
        env.Main.LoadR3Ui();
        env.Main.Preview.ChtItems.Single().IsSel = false;
        env.Main.LaunchGameCmd.Execute(null);
        Assert(env.Confirms == 2 &&
               env.Launches.Count == 2,
            "With no pending cheat selection launch needs no extra confirmation.");
    }

    // --no-gui is passed only to an RPCS3 that stores this option, and only for
    // a direct start. The normal launch keeps its single argument.
    private static void DirectLaunchArguments(string root)
    {
        const string target = "%RPCS3_GAMEID%:" + Serial;
        Assert(Rpcs3GameProcessLauncher.StartInfo(@"C:\with space\rpcs3.exe", @"C:\with space", target, noGui: false).ArgumentList.SequenceEqual([target]) &&
               Rpcs3GameProcessLauncher.StartInfo(@"C:\with space\rpcs3.exe", @"C:\with space", target, noGui: true) is
                   { UseShellExecute: false, Arguments: "" } direct &&
               direct.ArgumentList.SequenceEqual(["--no-gui", target]),
            "The options are separate arguments and the target stays last.");

        using var env = new Env(root, "direct");
        env.Select(withHash: true);
        var game = env.Main.GameList.SelGame!.Game;
        var launcher = new RecordingLauncher();
        var useCase = new GameLaunchUseCase(new Rpcs3BootPathResolver(), launcher);
        var exe = env.Install.ExePath;
        foreach (var (bytes, known) in new[]
                 {
                     ([], false),
                     ("Cannot perform installation in no-gui mode!\0"u8.ToArray(), false),
                     ("\0no-gui\0"u8.ToArray(), true),
                     ([.. new byte[(1024 * 1024) - 3], .. "\0no-gui\0"u8, .. new byte[2 * 1024 * 1024]], true),
                     ((byte[])[.. new byte[(1024 * 1024) + 7], .. "\0no-gui"u8], false)
                 })
        {
            File.WriteAllBytes(exe, bytes);
            Assert(Rpcs3CommandLine.SupportsNoGui(exe) == known, $"An rpcs3.exe of {bytes.Length} bytes: the option is {(known ? "known" : "unknown")}.");
            launcher.Calls.Clear();
            Assert(useCase.Launch(env.Install, game).Started && useCase.Launch(env.Install, game, direct: true).Started &&
                   launcher.Calls.SequenceEqual([(target, false), (target, known)]), "Only a direct start of an RPCS3 that knows the option uses it.");
        }

        Assert(!Rpcs3CommandLine.SupportsNoGui(exe + ".missing"), "A file that cannot be read knows no option.");
        WatchLaunch(env, game, target);
    }

    // The analysis boot: the game's own settings, two changes, and a file that
    // is not RPCS3's.
    private static void WatchLaunch(Env env, Rpcs3GameDescriptor game, string target)
    {
        var config = Path.Combine(Path.GetDirectoryName(env.Install.ExePath)!, "own", "watch-boot.yml");
        var launcher = new RecordingLauncher();
        var useCase = new GameLaunchUseCase(new Rpcs3BootPathResolver(), launcher, config);
        var global = Path.Combine(env.Install.CfgPath, "config.yml");
        Directory.CreateDirectory(env.Install.CustPath);
        var custom = Path.Combine(env.Install.CustPath, $"config_{game.Serial}.yml");
        File.WriteAllText(global, "Core:\n  PPU Decoder: Recompiler (LLVM)\n  SPU Block Size: Safe\nVideo:\n  Renderer: Vulkan\n");
        File.WriteAllText(custom, "Core:\n  SPU Block Size: Mega\n");
        var result = useCase.LaunchForWatch(env.Install, game);
        var written = File.ReadAllText(config);
        Assert(result is { Started: true, WatchPort: > 1024 } && launcher.Calls.Single().Target == target && launcher.Config == config,
            "The boot gets R3Config's own file: " + result.Detail);
        Assert(WatchBootConfig.IsWatchConfig(written, result.WatchPort) && written.Contains("SPU Block Size: Mega", StringComparison.Ordinal) &&
               written.Contains("Renderer: Vulkan", StringComparison.Ordinal), "The game's settings are kept below the two changes: " + written);
        Assert(File.ReadAllText(custom) == "Core:\n  SPU Block Size: Mega\n" && File.ReadAllText(global).Contains("Recompiler (LLVM)", StringComparison.Ordinal),
            "RPCS3's own files are untouched.");
        Assert(Rpcs3GameProcessLauncher.StartInfo("rpcs3.exe", ".", target, noGui: true, config).ArgumentList.SequenceEqual(["--no-gui", "--config", config, target]),
            "The target stays last.");
        // Which layer counts: the custom config, or the database entry without one.
        RecSyncSetting[] database = [new("Core", "SPU Block Size", "Giga"), new("Video/Vulkan", "Asynchronous Texture Streaming 2", "true")];
        var entry = WatchBootConfig.Build("Core:\n  SPU Block Size: Safe\n  PPU Threads: 2\n", null, database, 41234);
        Assert(entry.Contains("SPU Block Size: Giga", StringComparison.Ordinal) && entry.Contains("PPU Threads: 2", StringComparison.Ordinal) &&
               entry.Contains("Asynchronous Texture Streaming 2: true", StringComparison.Ordinal) && WatchBootConfig.IsWatchConfig(entry, 41234),
            "Without a custom config the database entry lies over config.yml: " + entry);
        var own = WatchBootConfig.Build(null, "Core:\n  SPU Block Size: Mega\n  PPU Decoder: Recompiler (LLVM)\n", database, 41234);
        Assert(own.Contains("SPU Block Size: Mega", StringComparison.Ordinal) && !own.Contains("Asynchronous", StringComparison.Ordinal) &&
               WatchBootConfig.IsWatchConfig(own, 41234) && !WatchBootConfig.IsWatchConfig(own, 41235), "A custom config replaces the database entry: " + own);
        File.WriteAllText(custom, "- not a mapping\n");
        launcher.Calls.Clear();
        Assert(useCase.LaunchForWatch(env.Install, game) is { Started: false, Error: GameLaunchError.LaunchFailed } && launcher.Calls.Count == 0,
            "Settings that cannot be read start nothing.");
        File.Delete(custom);
        File.Delete(global);
    }

    // The play button needs a game and a closed RPCS3, not an analysis. After a
    // change was applied the program asks; only a yes starts the game.
    private static void PlayAndTheQuestionAfterAChange(string root)
    {
        using var env = new Env(root, "play");
        var questions = new List<string>();
        var answer = false;
        env.Main.DirectLaunch = (install, game) =>
        {
            env.Launches.Add((install, game));
            return env.Result;
        };
        env.Main.AskPlay = (message, _) =>
        {
            questions.Add(message);
            return answer;
        };
        Assert(!env.Main.PlayCmd.CanRun(null), "Without a game there is nothing to play.");
        env.Main.ReportApplied("applied", "title");
        Assert(questions.Count == 0 && env.Infos.Count == 1 && env.Launches.Count == 0, "Where no game can start, the result is only reported.");

        env.Select(withHash: false);
        typeof(MainVm).GetField("_install", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(env.Main, null);
        Assert(env.Main.PlayCmd.CanRun(null) && !env.Main.LaunchGameCmd.CanRun(null), "The saved RPCS3 is enough to play.");
        env.Main.ReportApplied("applied", "title");
        Assert(questions.Single().Contains("applied", StringComparison.Ordinal) && env.Launches.Count == 0 && env.Infos.Count == 1, "A no starts nothing.");

        answer = true;
        env.Main.ReportApplied("applied", "title");
        Assert(env.Launches.Single().Game.Serial == Serial && env.Main.RunUi && !env.Main.PlayCmd.CanRun(null), "A yes starts the selected game once.");
        env.Main.ReportApplied("applied", "title");
        Assert(questions.Count == 2 && env.Launches.Count == 1 && env.Infos.Count == 2, "While it runs there is no question.");
        env.Main.LoadR3Ui();
        env.Main.PlayCmd.Execute(null);
        Assert(env.Launches.Count == 2, "The button starts it the same way.");
        env.Main.LoadR3Ui();
        env.Running = true;
        env.Main.PlayCmd.Execute(null);
        Assert(env.Launches.Count == 2, "A running RPCS3 blocks a second one at the click.");

        // Play sits in the game identity card, not in the shell header: the owner
        // asked why a game button floated above the whole window (2026-12-23), so
        // it moved next to the game it starts.
        //
        // Discovery has no button at all since 2026-12-24, when the owner turned it
        // off because RPCS3's own Cheat Manager already does the search it offered.
        // The window still exists and still opens on Ctrl+Shift+F8; what this guards
        // is that no advertised door to it comes back without that being decided.
        var repo = FindRepo();
        var window = File.ReadAllText(Path.Combine(repo, "App", "Main.xaml"));
        var card = File.ReadAllText(Path.Combine(repo, "App", "Ctrl", "GameIdentityTemplate.xaml"));
        Assert(card.Contains("{Binding PlayCmd}", StringComparison.Ordinal) && !window.Contains("App.DiscoveryButton", StringComparison.Ordinal),
            "Play belongs to the game card and the main window offers no discovery button.");
    }

    private static void DiscoveryHostUsesTheSameChecks(string root)
    {
        using var env = new Env(root, "discovery-host");
        env.Main.DirectLaunch = (install, game) =>
        {
            env.Launches.Add((install, game));
            return env.Result;
        };
        var host = env.Main.CreateDiscoveryLaunchHost();
        Assert(!host.CanLaunch && host.Launch(forWatch: false) is null && env.Launches.Count == 0, "Nothing starts without a selected game.");
        env.Select(withHash: true);

        // The library scan at startup knows the path before any analysis.
        typeof(MainVm).GetField("_install", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(env.Main, null);
        Assert(!env.Main.LaunchGameCmd.CanRun(null) && host.CanLaunch && host.EmulatorFolder == env.Install.RootPath, "The saved RPCS3 is enough for this window.");

        env.Running = true;
        Assert(host.Launch(forWatch: false) is null && env.Launches.Count == 0 && env.Infos.Count == 1, "A running RPCS3 blocks a second one at the click.");
        env.Running = false;
        host.Refresh();
        Assert(host.Launch(forWatch: false) is { Started: true } && env.Launches.Single().Game.Serial == Serial && env.Main.RunUi && !host.CanLaunch && !host.CanSelect,
            "A start locks the main window like the normal launch.");
        host.Refresh();
        env.Result = new GameLaunchResult(false, GameLaunchError.LaunchFailed, Detail: "synthetic");
        Assert(host.Launch(forWatch: false) is { Started: false } && !env.Main.RunUi && env.Infos.Count == 2, "A failed start is reported and locks nothing.");
        var watched = 0;
        env.Main.WatchLaunch = (_, _) =>
        {
            watched++;
            return new GameLaunchResult(true, GameLaunchError.None, ProcessId: 1, WatchPort: 2345);
        };
        env.Running = true;
        Assert(host.Launch(forWatch: true) is null && watched == 0, "The start for the check is blocked by a running RPCS3 too.");
        env.Running = false;
        host.Refresh();
        var launches = env.Launches.Count;
        Assert(host.Launch(forWatch: true) is { Started: true, WatchPort: 2345 } && watched == 1 && env.Launches.Count == launches && env.Main.RunUi,
            "It uses its own launch behind the same checks.");
        File.Delete(env.Install.ExePath);
        Assert(!host.CanLaunch && host.EmulatorFolder is null, "A missing rpcs3.exe is no RPCS3.");
    }

    // The NCL launch and analyze-again exist only inside the NCL dialog; the
    // main window has its own play button. No view offers the two, and Official / Canary / H-Canary never depend on NCL
    // discovery, conversion or session evidence.
    private static void LaunchLivesOnlyInsideTheNclDialog()
    {
        var ctrl = Path.Combine(FindRepo(), "App", "Ctrl");
        foreach (var path in Directory.GetFiles(ctrl, "*.xaml"))
        {
            var text = File.ReadAllText(path);
            var name = Path.GetFileName(path);
            Assert(!text.Contains("{Binding LaunchGameCmd}", StringComparison.Ordinal) &&
                   !text.Contains("{Binding HashRefreshCmd}", StringComparison.Ordinal) &&
                   !text.Contains("ReadinessPanel", StringComparison.Ordinal) &&
                   !text.Contains("NeedsRecovery", StringComparison.Ordinal),
                $"{name} must not host a shared launch/readiness panel.");
        }

        var canary = File.ReadAllText(Path.Combine(ctrl, "CanaryPatchView.xaml"));
        Assert(canary.Contains("{Binding FingerprintCaptureCmd}", StringComparison.Ordinal) &&
               canary.Contains("{Binding FingerprintReverifyCmd}", StringComparison.Ordinal),
            "The Canary view keeps its own capture and re-verification controls.");
        Assert(File.ReadAllText(Path.Combine(ctrl, "CheatPatchView.xaml"))
                   .Contains("{Binding FingerprintCaptureCmd}", StringComparison.Ordinal),
            "The Artemis view keeps its own fingerprint verification control.");

        Assert(typeof(MainVm).GetProperty("NeedsRecovery") is null &&
               typeof(MainVm).GetProperty("NeedsVerifiedNclSession") is null,
            "No cross-feature recovery condition may exist on MainVm.");

        var dialog = File.ReadAllText(Path.Combine(FindRepo(), "App", "View", "NclImportDlg.xaml"));
        Assert(dialog.Contains("{Binding EvidenceLaunchCmd}", StringComparison.Ordinal),
            "The NCL dialog hosts its own launch control.");
    }

    private static void NclHintsDistinguishMissingSession()
    {
        Assert(!UiText.GetText("Patch.Ncl.RunKeyNoSession").Equals(
                   UiText.GetText("Patch.Ncl.RunKeyNoneEligible"), StringComparison.Ordinal),
            "A missing session must have its own message, distinct from an incompatible cheat.");

        NclRunKeyCandidate Candidate(NclPpuDomainEvidenceCode code, bool eligible = false) =>
            new("PPU-" + Hash, eligible, code, null, null);
        Assert(NclImportVm.IsSessionEvidenceMissing([Candidate(NclPpuDomainEvidenceCode.SessionNotFound)]) &&
               NclImportVm.IsSessionEvidenceMissing([
                   Candidate(NclPpuDomainEvidenceCode.SessionNotFound),
                   Candidate(NclPpuDomainEvidenceCode.HashNotFound)]) &&
               !NclImportVm.IsSessionEvidenceMissing([]) &&
               !NclImportVm.IsSessionEvidenceMissing([
                   Candidate(NclPpuDomainEvidenceCode.SessionNotFound),
                   Candidate(NclPpuDomainEvidenceCode.Success)]) &&
               !NclImportVm.IsSessionEvidenceMissing([Candidate(NclPpuDomainEvidenceCode.NoLoadSegments)]) &&
               !NclImportVm.IsSessionEvidenceMissing([Candidate(NclPpuDomainEvidenceCode.Success, eligible: true)]),
            "Only candidates that failed for lack of a session of this game may use the missing-session hint; evidence that exists but does not cover the cheat stays an incompatibility.");

        // The post-exit action still exists and is named where no game runs;
        // the other hints are about the live reading (NclLiveEvidenceT).
        Assert(UiText.GetText("Patch.Ncl.NoPpu").Contains(
                   UiText.GetText("PatchReadiness.ReanalyzeAction"),
                   StringComparison.Ordinal),
            "Patch.Ncl.NoPpu must still name the post-exit analyze-again action.");
        foreach (var key in new[]
                 {
                     "Patch.Ncl.LogMissing",
                     "Patch.Ncl.NoSession",
                     "Patch.Ncl.RunKeyNoSession"
                 })
        {
            Assert(UiText.GetText(key).Length > 0, $"{key} must have text.");
        }
    }

    private static PatMatch CheatMatch(PatSrc source = PatSrc.Artemis)
    {
        var entry = new Rpcs3PatchEntry(
            "Launch Test Cheat",
            HashKind.Ppu,
            Hash,
            [new R3PatTgt("Launch Game", Serial, [Version])],
            "Cheat",
            PatRisk.Cheat,
            Notes: null,
            Author: "R3Test",
            PatVer: "1.0",
            Group: null,
            Source: source,
            Class: PatClass.Main,
            DepGroups: null);
        return new PatMatch(
            entry,
            MatStat.Match,
            Serial,
            Version,
            HasMeta: true,
            Reason: "Launch fixture.",
            TgtName: "Launch Game",
            TgtSer: Serial,
            TgtVer: Version);
    }

    internal static string FindRepo()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null &&
               !File.Exists(Path.Combine(dir.FullName, "App", "Ctrl", "CheatPatchView.xaml")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ??
            throw new InvalidOperationException("Repository root with App/Ctrl was not found.");
    }

    private static void Assert(bool condition, string message)
    {
        TestAssert.Assert(condition, message);
    }

    private sealed class Env : IDisposable
    {
        public Env(string root, string name, bool withCorpus = false)
        {
            var dir = Path.Combine(root, name);
            var data = Path.Combine(dir, "rpcs3");
            Directory.CreateDirectory(Path.Combine(data, "config"));
            Directory.CreateDirectory(Path.Combine(data, "patches"));
            var exe = Path.Combine(data, "rpcs3.exe");
            File.WriteAllBytes(exe, []);
            Install = Rpcs3InstallService.FromExe(exe);

            // A private settings file: no saved RPCS3 path, so no library scan.
            var settings = new SetSvc(Path.Combine(dir, "settings", "settings.json"));
            var cases = AppComposition.Build(
                new Rpcs3MutationGuard(() => Running));
            if (withCorpus)
            {
                cases = cases with
                {
                    NclManagedPatch = new NclManagedPatchUseCase(
                        new BundledCheatPatchService(),
                        cases.PatchMutation,
                        Path.Combine(FindRepo(), "App", "Data", "ncl.zip"))
                };
            }

            var services = new AppRuntimeServices(
                new AppFlow(cases),
                settings);
            Main = new MainVm(
                services,
                isRpcs3Running: () => Running,
                confirm: (_, _) =>
                {
                    Confirms++;
                    return Confirm;
                },
                launchGame: (install, game) =>
                {
                    Launches.Add((install, game));
                    return Result;
                },
                info: (message, _) => Infos.Add(message));

            typeof(MainVm)
                .GetField("_install", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(Main, Install);
            typeof(MainVm)
                .GetField("_exePath", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(Main, Install.ExePath);
            Main.LoadR3Ui();
        }

        public MainVm Main { get; }

        public Rpcs3InstallDescriptor Install { get; }

        public bool Running { get; set; }

        public bool Confirm { get; set; } = true;

        public int Confirms { get; private set; }

        public GameLaunchResult Result { get; set; } = new(
            true,
            GameLaunchError.None,
            "%RPCS3_GAMEID%:" + Serial,
            ProcessId: 4242);

        public List<(Rpcs3InstallDescriptor Install, Rpcs3GameDescriptor Game)> Launches { get; } = [];

        public List<string> Infos { get; } = [];

        public void Select(bool withHash, bool inRpcs3 = true)
        {
            var game = new Rpcs3GameDescriptor(
                Serial,
                "Launch Game",
                Path.Combine(Install.RootPath, "dev_hdd0", "game", Serial),
                Version,
                withHash ? Hash : null,
                null);
            Main.GameList.SelGame = new GameVm(
                game,
                null,
                new RecSum(Serial, 0, 0, 0, 0, 0, 0, []),
                Serial,
                "Launch Game",
                inRpcs3);
        }

        public void SelectGame(Rpcs3GameDescriptor game)
        {
            Main.GameList.SelGame = new GameVm(
                game,
                null,
                new RecSum(game.Serial, 0, 0, 0, 0, 0, 0, []),
                game.Serial,
                game.Title,
                true);
        }

        public void WriteLog(string text)
        {
            var path = Rpcs3LogLocator.PlainLogPaths(Install)[0];
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, text);
        }

        public void Dispose()
        {
            Main.Dispose();
        }
    }

    private sealed class RecordingLauncher : IRpcs3GameProcessLauncher
    {
        public List<(string Target, bool NoGui)> Calls { get; } = [];

        public string? Config { get; private set; }

        public int Start(string executablePath, string workingDirectory, string bootTarget, bool noGui, string? configPath = null)
        {
            Calls.Add((bootTarget, noGui));
            Config = configPath;
            return 4242;
        }
    }

    private sealed class ThrowingLauncher : IRpcs3GameProcessLauncher
    {
        public int Start(string executablePath, string workingDirectory, string bootTarget, bool noGui, string? configPath = null) =>
            throw new InvalidOperationException("The launch service must not start a process here.");
    }
}
