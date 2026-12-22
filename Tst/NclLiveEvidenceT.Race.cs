using System.IO;
using System.Windows.Threading;
using R3Config.Lang;
using R3Config.Mdl;
using R3Config.Svc;
using R3Config.Vm;

namespace R3Config.Tests;

// G15.1: every eligibility and preview result is bound to the boot, process
// and log it was measured against. The dialog's race probe changes the
// evidence deterministically while a result is in flight. A stale result must
// never publish; an undisturbed one (the negative control) must.
internal static partial class NclLiveEvidenceT
{
    private const string StopLine = "X SYS: Stopping emulator...\n";

    private static void CollectorBindsTheRequestedAppVersion()
    {
        var (serial, version, hash, _) = Identities[0];
        var key = "PPU-" + hash;
        var requested = Head(serial, version) + SegmentBoot(hash, "10000");
        var other = StopLine + Head(serial, "09.99") + SegmentBoot(hash, "20000");

        var legacy = NclPpuAddressDomainEvidenceCollector.CollectText(
            requested + other, serial, key, "RPCS3.log");
        Assert(legacy.Code == NclPpuDomainEvidenceCode.Success &&
               legacy.Domains.All(item => item.GuestStart == 0x20000),
            "Without a requested APP_VER the latest boot of the serial stays the evidence.");

        var bound = NclPpuAddressDomainEvidenceCollector.CollectText(
            requested + other, serial, key, "RPCS3.log", version);
        Assert(bound.Code == NclPpuDomainEvidenceCode.Success &&
               bound.Domains.Count > 0 &&
               bound.Domains.All(item => item.GuestStart == 0x10000),
            "A later boot of another APP_VER sharing the PPU hash must never supply the evidence.");

        var onlyOther = NclPpuAddressDomainEvidenceCollector.CollectText(
            Head(serial, "09.99") + SegmentBoot(hash, "20000"), serial, key, "RPCS3.log", version);
        Assert(onlyOther.Code == NclPpuDomainEvidenceCode.SessionNotFound && !onlyOther.IsOk,
            "Only boots of another APP_VER: no session of the requested version.");

        var unversioned = NclPpuAddressDomainEvidenceCollector.CollectText(
            "X SYS: Serial: " + serial + "\n" + SegmentBoot(hash, "10000"), serial, key, "RPCS3.log", version);
        Assert(unversioned.Code == NclPpuDomainEvidenceCode.Success,
            "A boot that logs no APP_VER keeps the serial-only behaviour.");

        var path = Path.Combine(Path.GetTempPath(), "R3Test-NclBoot-" + Guid.NewGuid().ToString("N") + ".log");
        try
        {
            File.WriteAllText(path, "X RPCS3 banner\n" + requested + other);
            var incremental = new NclLiveSessionReader(path, serial, "09.99", null);
            var live = incremental.Update();
            var fresh = new NclLiveSessionReader(path, serial, "09.99", null).Update();
            Assert(live.BootOffset is > 0 &&
                   live.BootOffset == fresh.BootOffset &&
                   live.BootPrefixSha256 is not null &&
                   live.BootPrefixSha256 == fresh.BootPrefixSha256 &&
                   live.SessionId != fresh.SessionId,
                "Two independent reads of one boot agree on its offset and log prefix, not on the per-reader id.");

            File.AppendAllText(path, StopLine + Head(serial, "09.99") + SegmentBoot(hash, "20000"));
            var rebooted = incremental.Update();
            Assert(rebooted.BootOffset > live.BootOffset,
                "A reboot of the same game in the same log is a different boot.");

            // Two emulator runs: the banner, the size and the boot offset are
            // the same; only the line times differ, as RPCS3 logs them.
            var banner = new string('B', 600) + "\n";
            string Run(string time) =>
                banner + (Head(serial, version) + SegmentBoot(hash, "10000"))
                    .Replace("X ", time + " ", StringComparison.Ordinal);
            var firstRun = Run("0:00:07.100000");
            var secondRun = Run("0:00:07.200000");
            Assert(firstRun.Length == secondRun.Length, "The fixture runs must have one size.");
            File.WriteAllText(path, firstRun);
            var one = new NclLiveSessionReader(path, serial, version, null).Update();
            var origin = NclPpuAddressDomainEvidenceCollector.CollectFile(path, serial, key, version).Origin;
            Assert(one.BootRecordSha256 is { Length: 64 } &&
                   one.BootRecordSha256 == origin?.BootRecordSha256 &&
                   origin?.LogSha256 == NclPpuAddressDomainEvidenceCollector.HashLog(path),
                "The live reader and the collector must name one boot and one log identically.");
            File.AppendAllText(path, "0:00:09.000000 SYS: later line\n");
            Assert(new NclLiveSessionReader(path, serial, version, null).Update().BootRecordSha256 == one.BootRecordSha256,
                "Lines logged after the executable hash do not change the boot record.");
            File.WriteAllText(path, secondRun);
            var two = new NclLiveSessionReader(path, serial, version, null).Update();
            Assert(two.BootOffset == one.BootOffset && two.BootPrefixSha256 == one.BootPrefixSha256,
                "The fixture must reproduce the case that the offset and the log prefix cannot separate.");
            Assert(two.BootRecordSha256 != one.BootRecordSha256,
                "A second emulator run with the same banner and boot offset is a different boot.");
            File.WriteAllText(path, banner + Head(serial, version));
            Assert(new NclLiveSessionReader(path, serial, version, null).Update().BootRecordSha256 is null,
                "A boot that logged no executable hash has no complete record.");
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static void PreviewRaceBindsToTheMeasuredBoot(Dispatcher dispatcher, string root)
    {
        var identity = FindEligibleIdentity(dispatcher, root);
        var otherSerial = identity.Serial == Identities[3].Serial
            ? Identities[2].Serial
            : Identities[3].Serial;
        var reboot = StopLine + Head(identity.Serial, identity.Version) + Boot(identity.Hash);

        // Negative control: nothing changes, the preview publishes.
        PreviewRace(dispatcher, root, identity, "race-control", "published",
            (_, _) => { }, expectPublished: true);

        // Same-game reboot in the same RPCS3 process, before and after the
        // evidence is read. The reboot logs the identical hash.
        PreviewRace(dispatcher, root, identity, "race-reboot-acquired", "acquired",
            (_, log) => log.Append(reboot), expectPublished: false);
        PreviewRace(dispatcher, root, identity, "race-reboot-published", "published",
            (_, log) => log.Append(reboot), expectPublished: false);

        // Same serial, another APP_VER, identical PPU hash.
        PreviewRace(dispatcher, root, identity, "race-wrong-version", "acquired",
            (_, log) => log.Append(StopLine + Head(identity.Serial, "09.99") + Boot(identity.Hash)),
            expectPublished: false);

        // Another game boots with the same hash.
        PreviewRace(dispatcher, root, identity, "race-wrong-game", "acquired",
            (_, log) => log.Append(StopLine + Head(otherSerial, identity.Version) + Boot(identity.Hash)),
            expectPublished: false);

        // The same boot offset logs another executable: the log is truncated
        // and rewritten in place, then rewritten by a run that differs only in
        // its line times, then replaced by a shorter one.
        var otherHash = new string('e', 40);
        PreviewRace(dispatcher, root, identity, "race-ppu-changed", "published",
            (_, log) => log.Replace(Head(identity.Serial, identity.Version) + Boot(otherHash)),
            expectPublished: false);
        PreviewRace(dispatcher, root, identity, "race-log-replaced", "published",
            (_, log) => log.Replace((Head(identity.Serial, identity.Version) + Boot(identity.Hash))
                .Replace("X ", "Y ", StringComparison.Ordinal)),
            expectPublished: false);
        PreviewRace(dispatcher, root, identity, "race-log-truncated", "published",
            (_, log) => log.Replace(Head(identity.Serial, identity.Version)),
            expectPublished: false);

        // The evidence itself is read from another run, and the bound run is
        // back before the result is revalidated: only the collector's own
        // origin can show it.
        PreviewRace(dispatcher, root, identity, "race-swapped-during-read", "acquired",
            (_, log) => log.Replace((Head(identity.Serial, identity.Version) + Boot(identity.Hash))
                .Replace("X ", "Y ", StringComparison.Ordinal)),
            expectPublished: false,
            restore: (_, log) => log.Replace(Head(identity.Serial, identity.Version) + Boot(identity.Hash)));

        // A new RPCS3 process, and the game exiting.
        PreviewRace(dispatcher, root, identity, "race-restart", "published",
            (env, _) => env.SetStartedUtc(DateTime.UtcNow.AddSeconds(-1)), expectPublished: false);
        PreviewRace(dispatcher, root, identity, "race-exit", "published",
            (env, _) => env.Running = false, expectPublished: false);

        EligibilityRace(dispatcher, root, identity);
        OfflinePreviewRace(dispatcher, root);
        OfflineLogReplacement(dispatcher, root, swapBack: false);
        OfflineLogReplacement(dispatcher, root, swapBack: true);
    }

    // Offline: the log is replaced by one of the same size and write time. With
    // swapBack the original returns before the result is revalidated, so only
    // the log the evidence was read from can show the replacement.
    private static void OfflineLogReplacement(Dispatcher dispatcher, string root, bool swapBack)
    {
        var (serial, _, hash, _) = Identities[0];
        using var env = new NclEvidenceDialogT.Env(root, swapBack ? "race-offline-swap" : "race-offline-same-size");
        env.Select(NclEvidenceDialogT.Game(hash));
        var original = NclEvidenceDialogT.SessionLog(serial, hash);
        var replacement = original.Replace("X ", "Y ", StringComparison.Ordinal);
        env.WriteLog(original);
        var logPath = Rpcs3LogLocator.PlainLogPaths(env.Install)[0];
        var written = File.GetLastWriteTimeUtc(logPath);
        void Put(string text)
        {
            File.WriteAllText(logPath, text);
            File.SetLastWriteTimeUtc(logPath, written);
        }

        var vm = env.OpenDialog();
        try
        {
            NclEvidenceDialogT.Pump(dispatcher, vm.InitializeAsync());
            vm.SelectedCheat = vm.Cheats.First(item => item.CanConvert && item.VersionProven);
            NclEvidenceDialogT.Pump(dispatcher, vm.CurrentOperation);
            Assert(vm.PreviewCmd.CanRun(null), "The offline replacement fixture must be previewable.");
            vm.RaceProbe = stage =>
            {
                if (stage == "acquired" && swapBack)
                {
                    Put(replacement);
                }
                else if (stage == "published")
                {
                    Put(swapBack ? original : replacement);
                }

                return Task.CompletedTask;
            };
            NclEvidenceDialogT.Pump(dispatcher, RunPreview(vm));
            vm.RaceProbe = null;
            Assert(new FileInfo(logPath).Length == original.Length && File.GetLastWriteTimeUtc(logPath) == written,
                "The replacement must keep the size and the write time.");
            Assert(!vm.HasPreview && vm.PreviewStatus == UiText.GetText("Patch.Ncl.EvidenceChanged"),
                (swapBack
                    ? "Evidence read from a log that was swapped in and out must be discarded: "
                    : "A log replaced with one of the same size and time must discard the preview: ") + vm.PreviewStatus);
        }
        finally
        {
            vm.Detach();
        }
    }

    // Offline (RPCS3 closed): the log is identified by size and write time. A
    // log written while the preview is prepared discards it; the untouched log
    // (the negative control) publishes.
    private static void OfflinePreviewRace(Dispatcher dispatcher, string root)
    {
        var (serial, _, hash, _) = Identities[0];
        var stale = UiText.GetText("Patch.Ncl.EvidenceChanged");
        foreach (var disturb in new[] { false, true })
        {
            using var env = new NclEvidenceDialogT.Env(root, disturb ? "race-offline-changed" : "race-offline-control");
            env.Select(NclEvidenceDialogT.Game(hash));
            env.WriteLog(NclEvidenceDialogT.SessionLog(serial, hash));
            var logPath = Rpcs3LogLocator.PlainLogPaths(env.Install)[0];
            var vm = env.OpenDialog();
            try
            {
                NclEvidenceDialogT.Pump(dispatcher, vm.InitializeAsync());
                vm.SelectedCheat = vm.Cheats.First(item => item.CanConvert && item.VersionProven);
                NclEvidenceDialogT.Pump(dispatcher, vm.CurrentOperation);
                Assert(vm.PreviewCmd.CanRun(null), "The offline fixture must be previewable.");
                var fired = false;
                vm.RaceProbe = stage =>
                {
                    if (disturb && stage == "published")
                    {
                        fired = true;
                        File.AppendAllText(logPath, "X SYS: written while the preview was prepared\n");
                    }

                    return Task.CompletedTask;
                };
                NclEvidenceDialogT.Pump(dispatcher, RunPreview(vm));
                vm.RaceProbe = null;
                Assert(disturb
                        ? fired && !vm.HasPreview && vm.PreviewStatus == stale && !vm.ApplyCmd.CanRun(null)
                        : vm.HasPreview,
                    (disturb ? "A log written in flight must discard the offline preview: " : "The untouched offline log must publish: ") +
                    vm.PreviewStatus);

                if (!disturb)
                {
                    // The published preview is revalidated again at Apply: a
                    // log written since then refuses before any confirmation.
                    File.AppendAllText(logPath, "X SYS: written after the preview\n");
                    vm.ApplyCmd.Execute(null);
                    NclEvidenceDialogT.Pump(dispatcher, vm.CurrentOperation);
                    var patches = Path.Combine(Path.GetDirectoryName(env.Install.ExePath)!, "patches");
                    Assert(vm.ResMsg == stale && !vm.HasPreview &&
                           (!Directory.Exists(patches) || Directory.GetFiles(patches, "*", SearchOption.AllDirectories).Length == 0),
                        "Apply must refuse a preview whose log changed after it was published: " + vm.ResMsg);
                }
            }
            finally
            {
                vm.Detach();
            }
        }
    }

    private static void PreviewRace(
        Dispatcher dispatcher,
        string root,
        (string Serial, string Version, string Title, string Hash) identity,
        string name,
        string stage,
        Action<NclEvidenceDialogT.Env, OpenLog> disturb,
        bool expectPublished,
        Action<NclEvidenceDialogT.Env, OpenLog>? restore = null)
    {
        using var rig = OpenEligible(dispatcher, root, identity, name, null) ??
            throw new InvalidOperationException("The race identity is no longer eligible: " + name);
        var vm = rig.Vm;
        var fired = false;
        var published = false;
        var stale = UiText.GetText("Patch.Ncl.EvidenceChanged");
        var staleSeen = false;
        vm.PropChg += (_, e) =>
        {
            published |= e.PropertyName == nameof(NclImportVm.HasPreview) && vm.HasPreview;
            staleSeen |= e.PropertyName == nameof(NclImportVm.PreviewStatus) && vm.PreviewStatus == stale;
        };
        vm.RaceProbe = current =>
        {
            if (!fired && current == stage)
            {
                fired = true;
                disturb(rig.Env, rig.Log);
            }
            else if (fired && current == "published")
            {
                restore?.Invoke(rig.Env, rig.Log);
            }

            return Task.CompletedTask;
        };

        NclEvidenceDialogT.Pump(dispatcher, RunPreview(vm));
        vm.RaceProbe = null;

        Assert(fired, name + ": the race probe must fire at " + stage + ".");
        if (expectPublished)
        {
            Assert(published && vm.HasPreview && !staleSeen,
                name + ": an undisturbed preview must publish: " + vm.PreviewStatus);
            return;
        }

        Assert(!published && !vm.HasPreview && staleSeen,
            name + ": a preview whose evidence changed in flight must be discarded: " + vm.PreviewStatus);
        Assert(!vm.ApplyCmd.CanRun(null),
            name + ": a discarded preview never enables Apply.");
    }

    // The first live measurement runs while the game reboots: its eligibility
    // is discarded, and the next boot is measured afresh.
    private static void EligibilityRace(
        Dispatcher dispatcher,
        string root,
        (string Serial, string Version, string Title, string Hash) identity)
    {
        var stale = UiText.GetText("Patch.Ncl.EvidenceChanged");
        var staleCounts = new List<int>();
        var fired = false;
        using var rig = OpenEligible(dispatcher, root, identity, "race-eligibility", (vm, log) =>
        {
            vm.PropChg += (_, e) =>
            {
                if (e.PropertyName == nameof(NclImportVm.RunKeyHint) && vm.RunKeyHint == stale)
                {
                    staleCounts.Add(vm.EligibleRunKeys.Count);
                }
            };
            vm.RaceProbe = current =>
            {
                if (!fired && current == "acquired")
                {
                    fired = true;
                    log.Append(StopLine + Head(identity.Serial, identity.Version) + Boot(identity.Hash));
                }

                return Task.CompletedTask;
            };
        }) ?? throw new InvalidOperationException("The reboot during eligibility left no eligible boot.");

        rig.Vm.RaceProbe = null;
        Assert(fired && staleCounts.Count > 0 && staleCounts.All(count => count == 0),
            "Eligibility measured while the game rebooted must be discarded, never published.");
        Assert(rig.Vm.EligibleRunKeys.Count == 1 && !rig.Vm.HasPreview,
            "The rebooted session is measured again and requires a fresh preview.");
    }

    private static (string Serial, string Version, string Title, string Hash) FindEligibleIdentity(
        Dispatcher dispatcher,
        string root)
    {
        var tried = 0;
        foreach (var identity in DialogIdentities())
        {
            if (tried++ >= 40)
            {
                break;
            }

            using var rig = OpenEligible(dispatcher, root, identity, "race-find-" + tried, null);
            if (rig is not null)
            {
                return identity;
            }
        }

        throw new InvalidOperationException("No bundled identity is eligible for the preview race.");
    }

    // A dialog whose running game has one eligible executable, or null when
    // the fixture's segment does not cover the identity's first cheat.
    private static RaceRig? OpenEligible(
        Dispatcher dispatcher,
        string root,
        (string Serial, string Version, string Title, string Hash) identity,
        string name,
        Action<NclImportVm, OpenLog>? beforeBoot)
    {
        NclEvidenceDialogT.Env? env = new NclEvidenceDialogT.Env(root, name);
        OpenLog? log = null;
        NclImportVm? vm = null;
        try
        {
            env.SetStartedUtc(DateTime.UtcNow.AddSeconds(-30));
            env.Select(NclEvidenceDialogT.Game(null, identity.Serial, identity.Title, identity.Version));
            log = new OpenLog(Rpcs3LogLocator.PlainLogPaths(env.Install)[0]);
            env.Running = true;
            env.Main.LoadR3Ui();
            vm = env.OpenDialog(liveInterval: Tick);
            NclEvidenceDialogT.Pump(dispatcher, vm.InitializeAsync());
            var cheat = vm.Cheats.FirstOrDefault(item => item.CanConvert && item.VersionProven);
            if (cheat is not null)
            {
                vm.SelectedCheat = cheat;
                NclEvidenceDialogT.Pump(dispatcher, vm.CurrentOperation);
                beforeBoot?.Invoke(vm, log);
                log.Append(Head(identity.Serial, identity.Version) + Boot(identity.Hash));
                var current = vm;
                if (WaitFor(dispatcher, () => current.RunKeys.Count == 1) &&
                    WaitFor(dispatcher, () => !current.IsBusy) &&
                    WaitFor(dispatcher, () => current.EligibleRunKeys.Count == 1 && !current.IsBusy, 1500) &&
                    current.PreviewCmd.CanRun(null))
                {
                    var rig = new RaceRig(env, log, current);
                    env = null;
                    log = null;
                    vm = null;
                    return rig;
                }
            }
        }
        finally
        {
            vm?.Detach();
            log?.Dispose();
            env?.Dispose();
        }

        return null;
    }

    private static string SegmentBoot(string hash, string virtualAddress) =>
        "X ppu_loader: ** Segment: p_type=0x1, p_vaddr=0x" + virtualAddress +
        ", p_filesz=0x1000, p_memsz=0x1000, flags=0x400005\n" +
        "X ppu_loader: PPU executable hash: PPU-" + hash + " (<- 15)\n";

    private sealed class RaceRig : IDisposable
    {
        public RaceRig(NclEvidenceDialogT.Env env, OpenLog log, NclImportVm vm)
        {
            Env = env;
            Log = log;
            Vm = vm;
        }

        public NclEvidenceDialogT.Env Env { get; }

        public OpenLog Log { get; }

        public NclImportVm Vm { get; }

        public void Dispose()
        {
            Vm.Detach();
            Log.Dispose();
            Env.Dispose();
        }
    }
}
