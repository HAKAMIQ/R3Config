using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows.Threading;
using R3Config.Application;
using R3Config.Lang;
using R3Config.Mdl;
using R3Config.Svc;
using R3Config.Vm;

namespace R3Config.Tests;

// The NCL dialog reads the running game's session from RPCS3.log without
// closing RPCS3. Phase 1 proves the existing analysis and evidence readers
// consume a log that a writer still holds open; the rest proves the dialog-
// scoped live reader and its integration: delayed and partial records, several
// game identities, wrong sessions, stale and replaced logs, process exit,
// cancellation, dialog closure, busy states and the unchanged Apply guard.
internal static partial class NclLiveEvidenceT
{
    private static readonly TimeSpan Tick = TimeSpan.FromMilliseconds(15);

    private static readonly (string Serial, string Version, string Hash, string Spu)[] Identities =
    [
        ("BCES00509", "01.00", "0123456789abcdef0123456789abcdef01234567", "1111111111111111111111111111111111111111"),
        ("BCUS98119", "01.00", "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", "2222222222222222222222222222222222222222"),
        ("NPUA80662", "02.10", "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb", "3333333333333333333333333333333333333333"),
        ("BLUS31171", "01.00", "cccccccccccccccccccccccccccccccccccccccc", "4444444444444444444444444444444444444444")
    ];

    public static void Run()
    {
        var root = Path.Combine(
            Path.GetTempPath(),
            "R3Test-NclLive-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                var dispatcher = Dispatcher.CurrentDispatcher;
                SynchronizationContext.SetSynchronizationContext(
                    new DispatcherSynchronizationContext(dispatcher));
                ExistingReadersConsumeAnOpenLog(root);
                ReaderHandlesDelayedAndPartialRecords(root);
                ReaderRejectsWrongStaleAndReplacedSessions(root);
                HostQueryFollowsTheProcess(dispatcher, root);
                DialogReadsTheRunningGameAcrossIdentities(dispatcher, root);
                WrongGameStaleAndBusyStatesFailClosed(dispatcher, root);
                ProcessExitCancellationAndDialogClosure(dispatcher, root);
                ManualRefreshAndNoRunningProcess(dispatcher, root);
                CollectorBindsTheRequestedAppVersion();
                PreviewRaceBindsToTheMeasuredBoot(dispatcher, root);
                MonitorReportsAndRecoversFromFailures(dispatcher, root);
                DialogWithdrawsEvidenceWhenTheWatchFails(dispatcher, root);
                SourceAndLocalizationContracts();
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

            Console.WriteLine("NCL live evidence PASS.");
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    // ---- Phase 1: the existing readers against a log held open -------------

    private static void ExistingReadersConsumeAnOpenLog(string root)
    {
        foreach (var identity in Identities)
        {
            var dir = Path.Combine(root, "p1-" + identity.Serial);
            var install = MakeInstall(dir);
            var logPath = Rpcs3LogLocator.PlainLogPaths(install)[0];
            Directory.CreateDirectory(Path.GetDirectoryName(logPath)!);
            var game = NclEvidenceDialogT.Game(
                null,
                identity.Serial,
                "Fixture " + identity.Serial,
                identity.Version);
            var runKey = "PPU-" + identity.Hash;
            var started = DateTime.UtcNow.AddMinutes(-1);
            var mark = new HCanLogMark(false, 0, null, string.Empty);
            var discovery = new HCanHashDiscoveryService();
            var probe = new PatchHashProbeService();
            var session = new HCanDiscoverySession(
                install.ExePath,
                identity.Serial,
                identity.Version,
                string.Empty,
                0,
                started,
                logPath,
                mark);

            using var log = new OpenLog(logPath);

            // Serial and APP_VER arrive first; the hash comes later.
            log.Append(Head(identity.Serial, identity.Version));
            Assert(!probe.Probe(install, game).HasHash,
                "A session that has not logged its executable hash must not yield one (" + identity.Serial + ").");
            Assert(!discovery.IsSelectedGameBooted(session),
                "The game is not booted before the PPU hash is logged (" + identity.Serial + ").");
            Assert(discovery.Read(session).Code == HashReadCode.NoExecutableHashes,
                "H-Canary discovery reports missing hashes, not an error, on a log still open (" + identity.Serial + ").");

            // The collector needs the load segments that precede the hash.
            log.Append(Boot(identity.Hash));
            var probed = probe.Probe(install, game);
            Assert(probed.HasHash &&
                   probed.PpuList.Contains(identity.Hash, StringComparer.OrdinalIgnoreCase),
                "The analysis probe must read the hash from a log held open by a writer (" + identity.Serial + ").");
            var read = discovery.Read(session);
            Assert(read.Code == HashReadCode.Found &&
                   read.Hashes.Any(item => item.Kind == HashKind.Ppu &&
                                           item.Value.Equals(identity.Hash, StringComparison.OrdinalIgnoreCase)),
                "The session reader must read the open log: " + read.Code + ".");
            Assert(discovery.IsSelectedGameBooted(session),
                "A logged PPU hash of the selected game means it booted (" + identity.Serial + ").");
            var domain = NclPpuAddressDomainEvidenceCollector.CollectFile(
                logPath,
                identity.Serial,
                runKey);
            Assert(domain.IsOk && domain.Code == NclPpuDomainEvidenceCode.Success && domain.Domains.Count > 0,
                "NCL address-domain evidence must be collected from the open log: " + domain.Code + " " + domain.Error);

            // Incremental: an SPU hash logged later shows up on the next read.
            log.Append("X spu_loader: SPU executable hash: SPU-" + identity.Spu + "\n");
            var again = discovery.Read(session);
            Assert(again.Hashes.Any(item => item.Kind == HashKind.Spu &&
                                            item.Value.Equals(identity.Spu, StringComparison.OrdinalIgnoreCase)),
                "SPU evidence logged later must appear on the next read (" + identity.Serial + ").");

            // The newest session decides: another game started after this one.
            log.Append("X SYS: Stopping emulator...\n" + Head("BLES99999", "01.00"));
            Assert(discovery.Read(session).Code == HashReadCode.WrongGame,
                "A later session of another game must be reported as a wrong game (" + identity.Serial + ").");
        }
    }

    // ---- the live reader: partial and delayed records ----------------------

    private static void ReaderHandlesDelayedAndPartialRecords(string root)
    {
        foreach (var identity in Identities)
        {
            var path = Path.Combine(root, "r1-" + identity.Serial + ".log");
            var reader = new NclLiveSessionReader(path, identity.Serial, identity.Version, null);
            Assert(reader.Update().State == NclLiveSessionState.NoLog, "A missing log is NoLog.");
            using var log = new OpenLog(path);
            Assert(reader.Update().State == NclLiveSessionState.Empty, "An empty log is Empty.");

            log.Append("X SYS: Title: Fixture\nX SYS: Path: somewhere\n");
            Assert(reader.Update().State == NclLiveSessionState.WaitingForGame,
                "No serial yet: the game has not started.");

            // A serial line RPCS3 is still writing is not a serial.
            log.Raw("X SYS: Serial: " + identity.Serial[..5]);
            var partial = reader.Update();
            Assert(partial.State == NclLiveSessionState.WaitingForGame && partial.Serial is null,
                "A partially written serial line must not be consumed.");
            log.Raw(identity.Serial[5..] + "\n");
            Assert(reader.Update().State == NclLiveSessionState.WaitingForGame,
                "The version line is part of identity: until APP_VER is logged the game is not verified.");

            log.Raw("X SYS: Version: APP_VER=" + identity.Version + " VERSION=" + identity.Version + "\n");
            var identified = reader.Update();
            Assert(identified.State == NclLiveSessionState.AwaitingHash &&
                   identified.Serial == identity.Serial && identified.AppVersion == identity.Version,
                "Serial and APP_VER verified, hash pending: " + identified.State);
            var offset = identified.Offset;

            log.Raw("X ppu_loader: PPU executable hash: PPU-" + identity.Hash[..20]);
            var halfHash = reader.Update();
            Assert(halfHash.State == NclLiveSessionState.AwaitingHash && halfHash.PpuHashes.Count == 0 &&
                   halfHash.Offset == offset,
                "A hash line that is not finished must not be read, and must not advance the reader.");
            log.Raw(identity.Hash[20..].ToUpperInvariant() + " (<- 15)\n");
            var verified = reader.Update();
            Assert(verified.State == NclLiveSessionState.Verified &&
                   verified.PpuHashes.SequenceEqual([identity.Hash]) && verified.Offset > offset,
                "The finished record is read once, normalized to lower case: " + string.Join(",", verified.PpuHashes));

            // Nothing new: nothing is read again and the answer is stable.
            var stable = reader.Update();
            Assert(stable.Offset == verified.Offset && stable.PpuHashes.Count == 1,
                "An unchanged log must not be rescanned or duplicate hashes.");

            log.Append("X spu_loader: SPU executable hash: SPU-" + identity.Spu + "\n");
            Assert(reader.Update().SpuHashes.SequenceEqual([identity.Spu]),
                "SPU evidence is acquired where it is logged.");

            log.Append("X SYS: Stopping emulator...\n");
            var stopped = reader.Update();
            Assert(stopped.SessionStopped && stopped.State == NclLiveSessionState.Verified,
                "A stopped session keeps the evidence it logged.");
            Assert(stopped.SessionId == verified.SessionId && verified.SessionId is not null,
                "Stopping and unrelated lines must not change the recorded boot.");
            log.Append("X ppu_loader: PPU executable hash: PPU-" + Identities[1].Hash + "\n");
            Assert(reader.Update().PpuHashes.SequenceEqual([identity.Hash]),
                "A hash after a stop marker cannot become evidence of the stopped boot.");
            log.Append(Head(identity.Serial, identity.Version) + Boot(identity.Hash) +
                       Head(identity.Serial, identity.Version));
            var restarted = reader.Update();
            Assert(restarted.State == NclLiveSessionState.AwaitingHash &&
                   restarted.SessionId != verified.SessionId && restarted.PpuHashes.Count == 0,
                "Repeated serials open new boots even when the stop marker is absent.");
        }
    }

    // ---- wrong sessions, other versions, stale and replaced logs ------------

    private static void ReaderRejectsWrongStaleAndReplacedSessions(string root)
    {
        var (serial, version, hash, _) = Identities[0];
        var other = Identities[1];

        // Another game is running: never evidence for this one.
        var wrong = Path.Combine(root, "wrong.log");
        using (var log = new OpenLog(wrong))
        {
            log.Append(Head(other.Serial, other.Version) + Boot(other.Hash));
            var snapshot = new NclLiveSessionReader(wrong, serial, version, null).Update();
            Assert(snapshot.State == NclLiveSessionState.WrongGame && snapshot.Serial == other.Serial &&
                   snapshot.PpuHashes.Count == 1,
                "Another game's session must be WrongGame; its hash is not this game's evidence.");
        }

        // Same serial, other version.
        var wrongVersion = Path.Combine(root, "wrongversion.log");
        using (var log = new OpenLog(wrongVersion))
        {
            log.Append(Head(serial, "09.99") + Boot(hash));
            Assert(new NclLiveSessionReader(wrongVersion, serial, version, null).Update().State ==
                   NclLiveSessionState.WrongVersion,
                "A running version that differs from the selected one is not evidence.");
        }

        // A log older than the RPCS3 process that should have written it.
        var stale = Path.Combine(root, "stale.log");
        File.WriteAllText(stale, Head(serial, version) + Boot(hash));
        File.SetLastWriteTimeUtc(stale, DateTime.UtcNow.AddHours(-2));
        var staleReader = new NclLiveSessionReader(stale, serial, version, DateTime.UtcNow.AddMinutes(-5));
        Assert(staleReader.Update().State == NclLiveSessionState.Stale,
            "A log written before the process started is stale.");
        Assert(new NclLiveSessionReader(stale, serial, version, DateTime.UtcNow.AddHours(-3)).Update().State ==
               NclLiveSessionState.Verified,
            "The same log is current for a process that started before it was written.");

        // The log is replaced by a new RPCS3 start, smaller and then larger.
        var replaced = Path.Combine(root, "replaced.log");
        using (var log = new OpenLog(replaced))
        {
            var reader = new NclLiveSessionReader(replaced, serial, version, null);
            log.Append(Head(serial, version) + Boot(hash));
            Assert(reader.Update().State == NclLiveSessionState.Verified, "First session verified.");

            log.Replace(Head(other.Serial, other.Version));
            var smaller = reader.Update();
            Assert(smaller.State == NclLiveSessionState.WrongGame && smaller.PpuHashes.Count == 0,
                "A truncated and rewritten log is a new session: nothing of the old one may remain.");

            var later = Head(serial, version) + Boot(other.Hash) +
                        "X spu_loader: padding padding padding padding padding padding padding padding\n";
            log.Replace(later + later);
            var larger = reader.Update();
            Assert(larger.State == NclLiveSessionState.Verified &&
                   larger.PpuHashes.SequenceEqual([other.Hash]),
                "A replacement that is larger than the old log is still detected: " +
                string.Join(",", larger.PpuHashes));
        }

        // Two sessions in one file: only the newest counts.
        var twoSessions = Path.Combine(root, "two.log");
        using (var log = new OpenLog(twoSessions))
        {
            log.Append(Head(serial, version) + Boot(hash) + "X SYS: Stopping emulator...\n" +
                       Head(serial, version));
            var snapshot = new NclLiveSessionReader(twoSessions, serial, version, null).Update();
            Assert(snapshot.State == NclLiveSessionState.AwaitingHash && snapshot.PpuHashes.Count == 0,
                "A new session of the same game starts without the previous session's hashes.");
        }

        // Missing evidence is not an error and not a hash.
        var noHash = Path.Combine(root, "nohash.log");
        using (var log = new OpenLog(noHash))
        {
            log.Append(Head(serial, version));
            Assert(new NclLiveSessionReader(noHash, serial, version, null).Update().State ==
                   NclLiveSessionState.AwaitingHash,
                "A game without a logged executable hash stays AwaitingHash.");
        }
    }

    // ---- the host side ------------------------------------------------------

    private static void HostQueryFollowsTheProcess(Dispatcher dispatcher, string root)
    {
        using var env = new NclEvidenceDialogT.Env(root, "host");
        env.Select(NclEvidenceDialogT.Game(null));
        var host = HostOf(env);
        var changes = 0;
        host.StateChanged += (_, _) => changes++;
        var started = new DateTime(2026, 12, 16, 8, 0, 0, DateTimeKind.Utc);
        env.SetStartedUtc(started);

        Assert(!host.QueryRunning().Running, "No process: not running.");
        env.Running = true;
        var running = host.QueryRunning();
        Assert(running.Running && running.StartedUtc == started && host.IsRpcs3Running && changes >= 1,
            "A process that started after the last check is seen at once, with its start time.");
        env.Running = false;
        var before = changes;
        Assert(!host.QueryRunning().Running && !host.IsRpcs3Running && changes > before,
            "A process that exited is seen at once and the dialog is told.");
    }

    // ---- the dialog ---------------------------------------------------------

    private static void DialogReadsTheRunningGameAcrossIdentities(Dispatcher dispatcher, string root)
    {
        var passed = 0;
        var tried = 0;
        foreach (var identity in DialogIdentities())
        {
            if (passed >= 3 || tried++ >= 40)
            {
                break;
            }

            if (RunLiveFlow(dispatcher, root, identity, tried))
            {
                passed++;
            }
        }

        Console.WriteLine("NCL live dialog identities: passed " + passed + " of " + tried + " tried.");
        Assert(passed >= 3,
            "The live flow must work for several game identities of the bundled corpus; passed " + passed + ".");
    }

    private static bool RunLiveFlow(
        Dispatcher dispatcher,
        string root,
        (string Serial, string Version, string Title, string Hash) identity,
        int index)
    {
        using var env = new NclEvidenceDialogT.Env(root, "live-" + index);
        var started = DateTime.UtcNow.AddSeconds(-30);
        env.SetStartedUtc(started);
        env.Select(NclEvidenceDialogT.Game(
            null,
            identity.Serial,
            identity.Title,
            identity.Version));
        var logPath = Rpcs3LogLocator.PlainLogPaths(env.Install)[0];
        Directory.CreateDirectory(Path.GetDirectoryName(logPath)!);
        using var log = new OpenLog(logPath);
        env.Running = true;
        env.Main.LoadR3Ui();
        var vm = env.OpenDialog(liveInterval: Tick);
        NclEvidenceDialogT.Pump(dispatcher, vm.InitializeAsync());
        var cheat = vm.Cheats.FirstOrDefault(item => item.CanConvert && item.VersionProven);
        if (cheat is null)
        {
            vm.Detach();
            return false;
        }

        vm.SelectedCheat = cheat;
        NclEvidenceDialogT.Pump(dispatcher, vm.CurrentOperation);

        Assert(WaitFor(dispatcher, () => vm.LiveStatus == UiText.GetText("Patch.Ncl.Live.Waiting")),
            "RPCS3 is running but the game has not started: the dialog says it is waiting. " + identity.Serial);
        Assert(vm.RunKeys.Count == 0 && !vm.PreviewCmd.CanRun(null),
            "No evidence yet: no run key, no preview.");

        log.Append("X SYS: Title: " + identity.Title + "\n");
        log.Raw("X SYS: Serial: " + identity.Serial[..4]);
        Pump(dispatcher, 8);
        Assert(vm.RunKeys.Count == 0, "A serial line that is not finished is not read.");
        log.Raw(identity.Serial[4..] + "\n");
        log.Append("X SYS: Version: APP_VER=" + identity.Version + " VERSION=" + identity.Version + "\n");
        Assert(WaitFor(dispatcher, () => vm.LiveStatus == UiText.GetText("Patch.Ncl.Live.Reading")),
            "Identity verified, hash pending: reading. " + vm.LiveStatus);

        log.Append("X ppu_loader: ** Segment: p_type=0x1, p_vaddr=0x10000, p_filesz=0x10000000, p_memsz=0x10000000, flags=0x400005\n");
        log.Raw("X ppu_loader: PPU executable hash: PPU-" + identity.Hash[..30]);
        Pump(dispatcher, 8);
        Assert(vm.RunKeys.Count == 0, "A hash that is not finished is not a run key.");
        log.Raw(identity.Hash[30..] + " (<- 15)\n");

        if (!WaitFor(dispatcher, () => vm.RunKeys.Count == 1))
        {
            Assert(false, "The live hash never became a run key for " + identity.Serial + ": " + vm.LiveStatus);
        }

        Assert(WaitFor(dispatcher, () => !vm.IsBusy), "Live analysis must settle after verification.");
        Assert(!vm.LiveLoop.IsCompleted, "Verification must keep the watch running.");
        if (vm.EligibleRunKeys.Count != 1)
        {
            // The fixture's segment does not cover this cheat's addresses:
            // the evidence is real but the cheat is not eligible. Not a flow
            // failure, and this identity says nothing about the flow.
            Assert(vm.SelectedRunKey is null && !vm.PreviewCmd.CanRun(null),
                "An ineligible executable must never enable Preview.");
            vm.Detach();
            return false;
        }

        Assert(vm.SelectedCheat?.Name == cheat.Name,
            "The selected cheat must survive live discovery.");
        Assert(vm.LiveStatus == UiText.Fmt("Patch.Ncl.Live.Verified", identity.Serial, identity.Version),
            "Identity verified message expected, got: " + vm.LiveStatus);
        Assert(vm.EvidenceHint == vm.LiveStatus,
            "While live evidence is shown, the host's close-RPCS3 hint must not replace it.");
        Assert(vm.PreviewCmd.CanRun(null),
            "Preview must be available while RPCS3 runs.");

        NclEvidenceDialogT.Pump(dispatcher, RunPreview(vm));
        Assert(vm.HasPreview, "Preview must succeed while RPCS3 runs: " + vm.PreviewStatus);

        // Apply stays blocked while RPCS3 runs, and writes nothing.
        vm.ApplyCmd.Execute(null);
        NclEvidenceDialogT.Pump(dispatcher, vm.CurrentOperation);
        Assert(vm.ResMsg == UiText.GetText("Patch.Ncl.Rpcs3Running"),
            "Apply must stay blocked while RPCS3 runs: " + vm.ResMsg);
        var patchesDir = Path.Combine(Path.GetDirectoryName(env.Install.ExePath)!, "patches");
        Assert(Directory.GetFiles(patchesDir).Length == 0 && !Directory.Exists(Path.Combine(patchesDir, "imported_patch.yml")),
            "A blocked Apply must not write any patch file.");

        log.Append("X SYS: Stopping emulator...\n" + Head(identity.Serial, identity.Version));
        Assert(WaitFor(dispatcher, () => vm.RunKeys.Count == 0 && !vm.HasPreview),
            "A new boot in the same process must discard the previous preview and run key.");
        Assert(vm.EligibleRunKeys.Count == 0 && !vm.PreviewCmd.CanRun(null),
            "A restarted game has no live eligibility until the new boot proves its hash.");
        log.Append(Boot(identity.Hash));
        Assert(WaitFor(dispatcher, () => vm.EligibleRunKeys.Count == 1 && !vm.IsBusy),
            "The same executable must be measured again when the second boot logs it.");
        Assert(!vm.HasPreview && vm.SelectedCheat?.Name == cheat.Name,
            "New evidence keeps the selected cheat and requires a fresh preview.");
        Assert(vm.EvidenceRefreshCmd.CanRun(null), "The manual refresh is available while RPCS3 runs.");
        vm.Detach();
        return true;
    }

    private static void WrongGameStaleAndBusyStatesFailClosed(Dispatcher dispatcher, string root)
    {
        var identity = Identities[0];
        using var env = new NclEvidenceDialogT.Env(root, "wrong");
        var started = DateTime.UtcNow.AddSeconds(-30);
        env.SetStartedUtc(started);
        env.Select(NclEvidenceDialogT.Game(null));
        var logPath = Rpcs3LogLocator.PlainLogPaths(env.Install)[0];
        Directory.CreateDirectory(Path.GetDirectoryName(logPath)!);
        File.WriteAllText(logPath, Head("BLES99999", "01.00") + Boot(Identities[1].Hash));
        env.Running = true;
        env.Main.LoadR3Ui();
        var vm = env.OpenDialog(liveInterval: Tick);
        NclEvidenceDialogT.Pump(dispatcher, vm.InitializeAsync());
        var cheat = vm.Cheats.First(item => item.CanConvert && item.VersionProven);
        vm.SelectedCheat = cheat;
        NclEvidenceDialogT.Pump(dispatcher, vm.CurrentOperation);

        Assert(WaitFor(dispatcher, () => vm.LiveStatus ==
                   UiText.Fmt("Patch.Ncl.Live.WrongGame", "BLES99999", identity.Serial)),
            "Another game's session must be reported as such: " + vm.LiveStatus);
        Assert(vm.RunKeys.Count == 0 && !vm.PreviewCmd.CanRun(null),
            "Evidence from another game must never become a run key.");

        // A log older than the process is stale, even when it names this game.
        File.WriteAllText(logPath, NclEvidenceDialogT.SessionLog(identity.Serial, identity.Hash));
        File.SetLastWriteTimeUtc(logPath, started.AddHours(-1));
        Pump(dispatcher, 12);
        Assert(vm.RunKeys.Count == 0,
            "A log written before this RPCS3 process started must be rejected.");

        // While the main window is busy the dialog neither reads nor changes.
        env.SetMainBusy(true);
        File.WriteAllText(logPath, Head(identity.Serial, identity.Version) + Boot(identity.Hash));
        Pump(dispatcher, 12);
        Assert(vm.RunKeys.Count == 0,
            "A busy host freezes the dialog: the game list may be rebuilding.");
        env.SetMainBusy(false);
        Assert(WaitFor(dispatcher, () => vm.RunKeys.Count == 1 && vm.EligibleRunKeys.Count == 1),
            "When the host is idle again the evidence is read: " + vm.LiveStatus);
        Assert(vm.SelectedCheat?.Name == cheat.Name, "The selected cheat is preserved.");

        NclEvidenceDialogT.Pump(dispatcher, RunPreview(vm));
        Assert(vm.HasPreview, "Preview before the evidence changes: " + vm.PreviewStatus);
        vm.Detach();
    }

    private static void ProcessExitCancellationAndDialogClosure(Dispatcher dispatcher, string root)
    {
        var identity = Identities[0];

        // Process exit: one final reading, the evidence is kept, the watch ends.
        using (var env = new NclEvidenceDialogT.Env(root, "exit"))
        {
            env.SetStartedUtc(DateTime.UtcNow.AddSeconds(-30));
            env.Select(NclEvidenceDialogT.Game(null));
            var logPath = Rpcs3LogLocator.PlainLogPaths(env.Install)[0];
            Directory.CreateDirectory(Path.GetDirectoryName(logPath)!);
            using var log = new OpenLog(logPath);
            env.Running = true;
            env.Main.LoadR3Ui();
            var vm = env.OpenDialog(liveInterval: Tick);
            NclEvidenceDialogT.Pump(dispatcher, vm.InitializeAsync());
            vm.SelectedCheat = vm.Cheats.First(item => item.CanConvert && item.VersionProven);
            NclEvidenceDialogT.Pump(dispatcher, vm.CurrentOperation);
            log.Append(Head(identity.Serial, identity.Version));
            Assert(WaitFor(dispatcher, () => vm.LiveStatus == UiText.GetText("Patch.Ncl.Live.Reading")),
                "Waiting for the hash: " + vm.LiveStatus);

            // The hash is logged and RPCS3 exits before the next reading.
            log.Append(Boot(identity.Hash) + "X SYS: Stopping emulator...\n");
            env.Running = false;
            Assert(WaitFor(dispatcher, () => vm.LiveLoop.IsCompleted),
                "The live watch must end when the process exits.");
            Assert(WaitFor(dispatcher, () => vm.RunKeys.Count == 1),
                "A hash logged just before exit must not be lost: " + vm.LiveStatus);
            Assert(vm.LiveStatus == UiText.GetText("Patch.Ncl.Live.Ended"),
                "The dialog says RPCS3 exited and the evidence is kept: " + vm.LiveStatus);
            vm.Detach();
        }

        // Dialog closure: the loop ends and nothing is read afterwards.
        using (var env = new NclEvidenceDialogT.Env(root, "close"))
        {
            env.SetStartedUtc(DateTime.UtcNow.AddSeconds(-30));
            env.Select(NclEvidenceDialogT.Game(null));
            var logPath = Rpcs3LogLocator.PlainLogPaths(env.Install)[0];
            Directory.CreateDirectory(Path.GetDirectoryName(logPath)!);
            using var log = new OpenLog(logPath);
            env.Running = true;
            env.Main.LoadR3Ui();
            var vm = env.OpenDialog(liveInterval: Tick);
            NclEvidenceDialogT.Pump(dispatcher, vm.InitializeAsync());
            Assert(WaitFor(dispatcher, () => vm.LiveStatus == UiText.GetText("Patch.Ncl.Live.Waiting")),
                "The watch runs while the dialog is open.");
            vm.Detach();
            Assert(WaitFor(dispatcher, () => vm.LiveLoop.IsCompleted),
                "Closing the dialog must cancel the watch.");
            log.Append(Head(identity.Serial, identity.Version) + Boot(identity.Hash));
            Pump(dispatcher, 10);
            Assert(vm.RunKeys.Count == 0 && vm.LiveStatus == UiText.GetText("Patch.Ncl.Live.Waiting"),
                "A closed dialog must not read or change anything.");
        }

        // Cancellation of the monitor itself, with no dialog involved.
        using (var env = new NclEvidenceDialogT.Env(root, "cancel"))
        {
            env.SetStartedUtc(DateTime.UtcNow.AddSeconds(-30));
            env.Running = true;
            env.Select(NclEvidenceDialogT.Game(null));
            env.Main.LoadR3Ui();
            var host = HostOf(env);
            var ticks = 0;
            var monitor = new NclLiveEvidenceMonitor(
                host,
                () => (identity.Serial, identity.Version, Path.Combine(root, "cancel.log")),
                () => false,
                _ =>
                {
                    ticks++;
                    return true;
                },
                Tick);
            monitor.Start();
            Assert(WaitFor(dispatcher, () => ticks >= 2), "The monitor must tick while RPCS3 runs.");
            monitor.Stop();
            Assert(WaitFor(dispatcher, () => monitor.Loop.IsCompleted), "Stop must end the loop.");
            var at = ticks;
            Pump(dispatcher, 10);
            Assert(ticks == at && !monitor.IsWatching, "A cancelled monitor must not tick again.");

            env.SetStartedUtc(null);
            NclLiveSessionSnapshot? unidentified = null;
            var unbound = new NclLiveEvidenceMonitor(
                host,
                () => throw new InvalidOperationException("An unbound process must not resolve a log."),
                () => false,
                tick =>
                {
                    unidentified = tick.Snapshot;
                    return false;
                },
                Tick);
            unbound.Start();
            Assert(WaitFor(dispatcher, () => unidentified is not null) &&
                   unidentified!.State == NclLiveSessionState.UnboundProcess,
                "An unknown process identity cannot consume a live log.");

            // One loop at a time: Start is idempotent while a watch is active.
            monitor.Start();
            var first = monitor.Loop;
            monitor.Start();
            Assert(ReferenceEquals(first, monitor.Loop),
                "A second Start while watching must not start an overlapping loop.");
            monitor.Shutdown();
        }
    }

    private static void ManualRefreshAndNoRunningProcess(Dispatcher dispatcher, string root)
    {
        var identity = Identities[0];

        // RPCS3 is not running: no watch at all, nothing is read by the dialog.
        using (var env = new NclEvidenceDialogT.Env(root, "idle"))
        {
            env.Select(NclEvidenceDialogT.Game(null));
            var vm = env.OpenDialog(liveInterval: Tick);
            NclEvidenceDialogT.Pump(dispatcher, vm.InitializeAsync());
            Assert(vm.LiveLoop.IsCompleted && vm.LiveStatus.Length == 0,
                "Without a running RPCS3 the dialog starts no live watch.");
            vm.Detach();
        }

        // Launch from the dialog starts the watch; the manual refresh reads now
        // and does not run the main window's post-exit analysis.
        using (var env = new NclEvidenceDialogT.Env(root, "launch"))
        {
            env.SetStartedUtc(DateTime.UtcNow.AddSeconds(-30));
            env.Select(NclEvidenceDialogT.Game(null));
            var logPath = Rpcs3LogLocator.PlainLogPaths(env.Install)[0];
            Directory.CreateDirectory(Path.GetDirectoryName(logPath)!);
            env.LaunchStartsProcess = true;
            var vm = env.OpenDialog(liveInterval: TimeSpan.FromMinutes(5));
            NclEvidenceDialogT.Pump(dispatcher, vm.InitializeAsync());
            vm.SelectedCheat = vm.Cheats.First(item => item.CanConvert && item.VersionProven);
            NclEvidenceDialogT.Pump(dispatcher, vm.CurrentOperation);
            Assert(vm.ShowEvidenceLaunch && vm.EvidenceLaunchCmd.CanRun(null), "Launch is offered.");
            vm.EvidenceLaunchCmd.Execute(null);
            Assert(env.Launches.Count == 1, "The launch goes through the existing command.");
            Assert(WaitFor(dispatcher, () => !vm.LiveLoop.IsCompleted || vm.LiveStatus.Length > 0),
                "A started game starts the live watch.");

            // The interval is minutes: only the manual refresh can read now.
            File.WriteAllText(logPath, Head(identity.Serial, identity.Version) + Boot(identity.Hash));
            Assert(vm.ShowEvidenceRefresh && vm.EvidenceRefreshCmd.CanRun(null),
                "The manual refresh stays available inside the dialog while RPCS3 runs.");
            vm.EvidenceRefreshCmd.Execute(null);
            Assert(WaitFor(dispatcher, () => vm.RunKeys.Count == 1 && vm.EligibleRunKeys.Count == 1),
                "The manual refresh must read the running session at once: " + vm.LiveStatus);
            Assert(!env.Main.IsBusy && env.Main.HashLaunchHint.IndexOf("still running", StringComparison.OrdinalIgnoreCase) < 0,
                "The manual refresh while running must not run the main window's analysis.");
            vm.Detach();
        }
    }

    // ---- source, localization and untouched workflows ----------------------

    private static void SourceAndLocalizationContracts()
    {
        var repo = Repo();
        string Read(string relative) => File.ReadAllText(Path.Combine(repo, relative));

        // Canary, Official and H-Canary know nothing of the live reader.
        foreach (var relative in new[]
                 {
                     "Core/Svc/Patch/HCan.cs",
                     "App/Vm/Main.Capture.Canary.cs",
                     "App/Vm/Main.PatchPresentation.cs",
                     "App/Vm/HCan.cs",
                     "App/Vm/HCan.Evi.cs",
                     "App/Vm/HCan.Io.cs",
                     "App/Ctrl/CanaryPatchView.xaml",
                     "App/Ctrl/OfficialPatchView.xaml",
                     "App/Ctrl/CheatPatchView.xaml",
                     "App/Ctrl/PatchView.xaml"
                 })
        {
            var text = Read(relative);
            Assert(!text.Contains("NclLive", StringComparison.Ordinal) &&
                   !text.Contains("QueryRunning", StringComparison.Ordinal),
                relative + " must not use the NCL live reader.");
        }

        // The shared refresh keeps its running guard and its post-exit job.
        var launch = Read("App/Vm/Main.Launch.cs");
        var refresh = launch[launch.IndexOf("private async Task RefreshHashEvidenceAsync", StringComparison.Ordinal)..];
        refresh = refresh[..refresh.IndexOf("private async void OnHCanaryHashChanged", StringComparison.Ordinal)];
        Assert(refresh.Contains("HashLaunchState.StillRunning", StringComparison.Ordinal) &&
               refresh.Contains("await DoAsync()", StringComparison.Ordinal),
            "RefreshHashEvidenceAsync must keep its running guard and its post-exit analysis.");

        // The dialog never runs the whole-library analysis from the live path.
        var monitor = Read("App/Vm/NclLiveEvidenceMonitor.cs");
        var reader = Read("Core/Svc/Ncl/NclLiveSessionReader.cs");
        foreach (var text in new[] { monitor, reader })
        {
            Assert(!text.Contains("DoAsync", StringComparison.Ordinal) &&
                   !text.Contains("LookupZip", StringComparison.Ordinal) &&
                   !text.Contains("WriteProcessMemory", StringComparison.Ordinal) &&
                   !text.Contains("File.Write", StringComparison.Ordinal) &&
                   !text.Contains("FileMode.Create", StringComparison.Ordinal),
                "The live reader must neither analyze the library nor scan the corpus nor write.");
        }

        Assert(reader.Contains("FileShare.ReadWrite | FileShare.Delete", StringComparison.Ordinal),
            "The live reader must open the log shared with its writer.");

        // NCL-specific states exist in both languages and never tell the user
        // to close RPCS3 merely to read.
        foreach (var language in new[] { "en-US", "ar-SA" })
        {
            var text = Read("App/Lang/" + language + ".json");
            foreach (var key in new[]
                     {
                         "Patch.Ncl.Live.Waiting", "Patch.Ncl.Live.Reading", "Patch.Ncl.Live.Verified",
                         "Patch.Ncl.Live.Insufficient", "Patch.Ncl.Live.WrongGame", "Patch.Ncl.Live.WrongVersion",
                         "Patch.Ncl.Live.Ended", "Patch.Ncl.Live.ReadError", "Patch.Ncl.Evidence.Refresh"
                     })
            {
                Assert(text.Contains("\"" + key + "\"", StringComparison.Ordinal),
                    language + " is missing " + key + ".");
            }
        }

        using var englishJson = System.Text.Json.JsonDocument.Parse(Read("App/Lang/en-US.json"));
        foreach (var key in new[]
                 {
                     "Patch.Ncl.NoPpu", "Patch.Ncl.LogMissing", "Patch.Ncl.NoSession",
                     "Patch.Ncl.RunKeyNoSession", "Patch.Ncl.Evidence.Needed", "Patch.Ncl.Live.Waiting",
                     "Patch.Ncl.Live.Reading", "Patch.Ncl.Live.Insufficient"
                 })
        {
            var english = englishJson.RootElement.GetProperty(key).GetString()!;
            Assert(!english.Contains("close RPCS3", StringComparison.OrdinalIgnoreCase) &&
                   !english.Contains("Close this dialog", StringComparison.OrdinalIgnoreCase),
                key + " must not ask to close RPCS3 or the dialog for read-only analysis.");
        }

        var dialog = Read("App/View/NclImportDlg.xaml");
        Assert(dialog.Contains("Patch.Ncl.Evidence.Refresh", StringComparison.Ordinal),
            "The NCL refresh button uses the NCL-specific label.");
    }

    // ---- helpers ------------------------------------------------------------

    private static INclEvidenceHost HostOf(NclEvidenceDialogT.Env env) =>
        (INclEvidenceHost)typeof(MainVm)
            .GetMethod("CreateNclEvidenceHost", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .Invoke(env.Main, null)!;

    private static Rpcs3InstallDescriptor MakeInstall(string dir)
    {
        var data = Path.Combine(dir, "rpcs3");
        Directory.CreateDirectory(Path.Combine(data, "config"));
        Directory.CreateDirectory(Path.Combine(data, "patches"));
        var exe = Path.Combine(data, "rpcs3.exe");
        File.WriteAllBytes(exe, []);
        return Rpcs3InstallService.FromExe(exe);
    }

    private static string Head(string serial, string version) =>
        "X SYS: Title: Fixture\n" +
        "X SYS: Serial: " + serial + "\n" +
        "X SYS: Version: APP_VER=" + version + " VERSION=" + version + "\n";

    private static string Boot(string hash) =>
        "X ppu_loader: ** Segment: p_type=0x1, p_vaddr=0x10000, p_filesz=0x10000000, p_memsz=0x10000000, flags=0x400005\n" +
        "X ppu_loader: PPU executable hash: PPU-" + hash + " (<- 15)\n";

    private static Task RunPreview(NclImportVm vm)
    {
        vm.PreviewCmd.Execute(null);
        return vm.CurrentOperation;
    }

    private static IEnumerable<(string Serial, string Version, string Title, string Hash)> DialogIdentities()
    {
        yield return (
            Identities[0].Serial,
            Identities[0].Version,
            "Uncharted 2: Among Thieves",
            Identities[0].Hash);

        var pattern = new Regex(
            @"^(?<title>.*?)\s+(?<serials>(?:[A-Z]{4}\d{5}\s+)+)(?<ver>\d\d\.\d\d)\.ncl$",
            RegexOptions.CultureInvariant);
        using var zip = ZipFile.OpenRead(NclEvidenceDialogT.CorpusPath());
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            Identities[0].Serial + "|" + Identities[0].Version
        };
        var salt = 0;
        foreach (var entry in zip.Entries.OrderBy(item => item.FullName, StringComparer.Ordinal))
        {
            var match = pattern.Match(Path.GetFileName(entry.FullName));
            if (!match.Success)
            {
                continue;
            }

            foreach (var serial in match.Groups["serials"].Value.Split(
                         ' ',
                         StringSplitOptions.RemoveEmptyEntries))
            {
                var key = serial + "|" + match.Groups["ver"].Value;
                if (!seen.Add(key))
                {
                    continue;
                }

                salt++;
                yield return (
                    serial,
                    match.Groups["ver"].Value,
                    match.Groups["title"].Value,
                    (salt.ToString("x2", System.Globalization.CultureInfo.InvariantCulture) + "9abcdef0123456789abcdef0123456789abcdef").PadRight(40, '0')[..40]);
            }
        }
    }

    private static bool WaitFor(Dispatcher dispatcher, Func<bool> condition, int milliseconds = 8000)
    {
        var clock = Stopwatch.StartNew();
        while (!condition())
        {
            if (clock.ElapsedMilliseconds > milliseconds)
            {
                return false;
            }

            Pump(dispatcher, 1);
        }

        return true;
    }

    private static void Pump(Dispatcher dispatcher, int rounds)
    {
        for (var i = 0; i < rounds; i++)
        {
            var frame = new DispatcherFrame();
            dispatcher.BeginInvoke(
                DispatcherPriority.Background,
                new Action(() => frame.Continue = false));
            Dispatcher.PushFrame(frame);
            Thread.Sleep(10);
        }
    }

    private static string Repo()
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

    // The writer: RPCS3 keeps its log open for writing while readers may open
    // it. FileShare.Read is the strictest sharing a writer can still allow.
    private sealed class OpenLog : IDisposable
    {
        private readonly FileStream _stream;

        public OpenLog(string path)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            _stream = new FileStream(
                path,
                FileMode.Create,
                FileAccess.Write,
                FileShare.Read);
        }

        public void Append(string text) => Raw(text);

        public void Raw(string text)
        {
            var bytes = Encoding.UTF8.GetBytes(text);
            _stream.Write(bytes, 0, bytes.Length);
            _stream.Flush(flushToDisk: true);
        }

        // A new RPCS3 start: the same open file, truncated, written afresh.
        public void Replace(string text)
        {
            _stream.SetLength(0);
            _stream.Position = 0;
            Raw(text);
        }

        public void Dispose() => _stream.Dispose();
    }
}
