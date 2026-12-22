using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using R3Config.Application;
using R3Config.Composition;
using R3Config.Mdl;
using R3Config.Svc;

namespace R3Config.Tests;

// 2026-12-15 compatibility update: five Config API keys are mapped and written
// only when the installed RPCS3 build is proven to declare them
// (Rpcs3SettingSupport). Fixtures are synthetic: temporary RPCS3 folders under
// the test root and the RecSync config API fixture. Nothing touches a real
// RPCS3 install or LocalAppData.
internal static class Rpcs3SettingSupportT
{
    private const string Serial = "BLUS30442";
    private static readonly DateTimeOffset Now = new(2026, 12, 15, 12, 0, 0, TimeSpan.Zero);

    // The installed reference build, the build R3Config's Round 16 history
    // names (c673da45, which lacks BD-ROM and SPU MMIO), and identities that
    // must never be trusted.
    private static readonly Rpcs3RuntimeBuild Current = Build(20663, "0ca5eb0efe50ec4e8aa07892ab86d57842246eb4");
    private static readonly Rpcs3RuntimeBuild Older = Build(20204, "c673da45");
    private static readonly Rpcs3RuntimeBuild OtherBranch = Build(20663, "0ca5eb0e") with { Branch = "WIP" };
    private static readonly Rpcs3RuntimeBuild PartialIdentity = Build(20663, "0ca5eb0e") with { Confidence = Rpcs3BuildIdentityState.Partial };

    private static readonly (string Section, string Key, string Value, string WikiKey)[] Five =
    [
        ("VFS", "Emulate HDD Read Speed", "true", "emulate hdd read speed"),
        ("VFS", "Emulate BD-ROM Read Speed", "true", "emulate bd-rom read speed"),
        ("Video", "Disable Blit Engine Upscaling", "true", "disable blit engine upscaling"),
        ("Core", "MFC Commands Shuffling Limit", "1", "mfc commands shuffling limit"),
        ("Core", "SPU MMIO Delay Enabled", "true", "spu mmio delay enabled")
    ];

    public static void Run()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"R3Test-SettingSupport-{Guid.NewGuid():N}");
        try
        {
            Run(tempRoot);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    public static void Run(string tempRoot)
    {
        var root = Path.Combine(tempRoot, "SettingSupport");
        Directory.CreateDirectory(root);

        CapabilityMatrix();
        ValueDomains();
        BlitSemantics();
        PlanStates(root);
        ApplyAndRestore(root);
        WriteBoundaryRefusals(root);
        BuildSwitch(root);
        StaleIdentity(root);
        GameSetupBoundary(root);
        InstalledAtApply(root);
        ConfigApiMerge();
        KnowledgeCorrections();
        Console.WriteLine("RPCS3 setting support PASS (5 build-gated keys: capability matrix, value domains, Blit semantics, plan states, apply/re-read/restore, write-boundary refusals, build switch, stale identity, Game Setup boundary, installed build at apply, Config API merge, knowledge corrections).");
    }

    private static Rpcs3RuntimeBuild Build(int number, string commit) =>
        new("0.0.43", number, commit, "master", "Alpha", "x86_64", Rpcs3BuildIdentityState.Exact);

    private static EvidenceScopeMatch At(string path, Rpcs3RuntimeBuild? build)
    {
        var index = path.IndexOf('/', StringComparison.Ordinal);
        return Rpcs3SettingSupport.Support(path[..index], path[(index + 1)..], build);
    }

    private static void CapabilityMatrix()
    {
        (string Path, int First)[] expected =
        [
            ("Core/MFC Commands Shuffling Limit", 12788),
            ("Video/Disable Blit Engine Upscaling", 19891),
            ("VFS/Emulate HDD Read Speed", 20084),
            ("VFS/Emulate BD-ROM Read Speed", 20211),
            ("Core/SPU MMIO Delay Enabled", 20294)
        ];
        Assert(Rpcs3SettingSupport.GatedKeys.Count == 5 &&
               expected.All(row => Rpcs3SettingSupport.GatedKeys.TryGetValue(row.Path, out var first) && first == row.First),
            "Exactly the five keys are gated, each at the build that first declared it.");

        foreach (var (path, first) in expected)
        {
            Assert(At(path, Build(first, "a")) == EvidenceScopeMatch.Match &&
                   At(path, Build(first - 1, "a")) == EvidenceScopeMatch.Mismatch,
                $"{path} must be supported from build {first} and refused at {first - 1}.");
            Assert(At(path, Current) == EvidenceScopeMatch.Match,
                $"{path} must be supported on the installed reference build 20663-0ca5eb0e.");
            Assert(At(path, null) == EvidenceScopeMatch.Unknown &&
                   At(path, PartialIdentity) == EvidenceScopeMatch.Unknown &&
                   At(path, OtherBranch) == EvidenceScopeMatch.Unknown &&
                   At(path, Current with { BuildNumber = null }) == EvidenceScopeMatch.Unknown,
                $"{path} must be Unknown without an Exact master identity, never assumed supported.");
        }

        // docs/Arch/RecSync.md (2026-10-20): c673da45 lacks SPU MMIO Delay
        // Enabled and Emulate BD-ROM Read Speed. The table must agree.
        Assert(At("Core/SPU MMIO Delay Enabled", Older) == EvidenceScopeMatch.Mismatch &&
               At("VFS/Emulate BD-ROM Read Speed", Older) == EvidenceScopeMatch.Mismatch &&
               At("VFS/Emulate HDD Read Speed", Older) == EvidenceScopeMatch.Match &&
               At("Video/Disable Blit Engine Upscaling", Older) == EvidenceScopeMatch.Match &&
               At("Core/MFC Commands Shuffling Limit", Older) == EvidenceScopeMatch.Match,
            "Build 20204 (c673da45) must lack exactly BD-ROM and SPU MMIO, as recorded in 2026-10.");

        Assert(At("Video/Write Color Buffers", null) == EvidenceScopeMatch.Match &&
               At("Core/SPU Block Size", Older) == EvidenceScopeMatch.Match,
            "Keys outside the gate keep their existing behaviour on every build, known or not.");
    }

    private static void ValueDomains()
    {
        foreach (var (section, key, _, wikiKey) in Five)
        {
            Assert(WikiSvc.TryGetSyncTarget(section, key, out var target) && target == wikiKey,
                $"{section}/{key} must be a sync target named '{wikiKey}'.");
            Assert(SettingsSectionMap.Classify(new CfgChg(section, key, "0", wikiKey, null, RecRisk.Unknown), out var fallback) == Rpcs3SettingsSection.Advanced && !fallback,
                $"{section}/{key} belongs to RPCS3's Advanced tab (settings_dialog.ui at 0ca5eb0e).");
        }

        foreach (var (section, key) in new[] { ("VFS", "Emulate HDD Read Speed"), ("VFS", "Emulate BD-ROM Read Speed"), ("Video", "Disable Blit Engine Upscaling"), ("Core", "SPU MMIO Delay Enabled") })
        {
            Assert(WikiSvc.IsSyncValue(section, key, "true") && WikiSvc.IsSyncValue(section, key, "false") &&
                   !WikiSvc.IsSyncValue(section, key, "True") && !WikiSvc.IsSyncValue(section, key, "1") &&
                   !WikiSvc.IsSyncValue(section, key, "yes") && !WikiSvc.IsSyncValue(section, key, " true"),
                $"{section}/{key} is a boolean and accepts only true/false.");
            Assert(PlanService.TryReadBuiltIn(section, key, out var value) && value == "false",
                $"{section}/{key} defaults to false in RPCS3.");
        }

        Assert(WikiSvc.IsSyncValue("Core", "MFC Commands Shuffling Limit", "0") &&
               WikiSvc.IsSyncValue("Core", "MFC Commands Shuffling Limit", "16") &&
               WikiSvc.IsSyncValue("Core", "MFC Commands Shuffling Limit", "1") &&
               !WikiSvc.IsSyncValue("Core", "MFC Commands Shuffling Limit", "-1") &&
               !WikiSvc.IsSyncValue("Core", "MFC Commands Shuffling Limit", "17") &&
               !WikiSvc.IsSyncValue("Core", "MFC Commands Shuffling Limit", "1.0") &&
               !WikiSvc.IsSyncValue("Core", "MFC Commands Shuffling Limit", "true"),
            "MFC Commands Shuffling Limit is cfg::uint<0, 16>: 0 and 16 pass, -1, 17 and non-integers fail.");
        Assert(PlanService.TryReadBuiltIn("Core", "MFC Commands Shuffling Limit", out var mfcDefault) && mfcDefault == "0",
            "MFC Commands Shuffling Limit defaults to 0.");

        Assert(!WikiSvc.TryGetSyncTarget("Core", "SPU MMIO Delay", out _) &&
               !PlanService.TryReadBuiltIn("Core", "SPU MMIO Delay", out _),
            "The companion SPU MMIO Delay value stays outside the map: R3Config never sets it.");
    }

    private static void BlitSemantics()
    {
        // d5694030 replaced Allow Blit Engine Upscaling (default false: no
        // upscaling) with Disable Blit Engine Upscaling (default false:
        // upscaling). The old key is never a sync target and never written.
        Assert(!WikiSvc.TryGetSyncTarget("Video", "Allow Blit Engine Upscaling", out _) &&
               !Rpcs3SettingSupport.IsGated("Video", "Allow Blit Engine Upscaling"),
            "The historical Allow Blit Engine Upscaling key is never mapped or written.");

        const string english = "To use resolution scaling for this title, enable the \"Allow Blit Engine Upscaling\" setting";
        var reviewed = NoteSvc.ExportReviewedWikiArabic();
        Assert(reviewed.TryGetValue(english, out var arabic) &&
               arabic.Contains("«Allow Blit Engine Upscaling»", StringComparison.Ordinal) &&
               arabic.Contains("«Disable Blit Engine Upscaling»", StringComparison.Ordinal) &&
               arabic.Contains("v0.0.42-19891", StringComparison.Ordinal) &&
               arabic.Contains("معاكس", StringComparison.Ordinal) &&
               arabic.Contains("معطلا", StringComparison.Ordinal),
            "The Arabic Blit note must keep the historical instruction and state the inverse current key and its default.");

        var notes = File.ReadAllText(Path.Combine(Root(), "App", "Data", "wiki-notes.json"));
        Assert(notes.Contains("enable the \\u0022Allow Blit Engine Upscaling\\u0022 setting", StringComparison.Ordinal),
            "The English Wiki note stays verbatim historical evidence.");
    }

    private static (Rpcs3InstallDescriptor Install, Rpcs3GameDescriptor Game, string Target, string Root) Env(string root, string name)
    {
        var folder = Path.Combine(root, name);
        var config = Path.Combine(folder, "config");
        var custom = Path.Combine(config, "custom_configs");
        Directory.CreateDirectory(custom);
        Directory.CreateDirectory(Path.Combine(folder, "patches"));
        File.WriteAllText(Path.Combine(config, "config.yml"), "Video:\n  Write Color Buffers: false\n");
        var install = new Rpcs3InstallDescriptor(folder, Path.Combine(folder, "rpcs3.exe"), config, custom, Path.Combine(folder, "patches"), Path.Combine(config, "patch_config.yml"));
        var game = new Rpcs3GameDescriptor(Serial, "Midnight Club: Los Angeles", Path.Combine(folder, "game"), "01.06", null, null);
        var target = Path.Combine(custom, $"config_{Serial}.yml");

        // An existing custom config with a user companion value and unrelated settings.
        File.WriteAllText(target, "Core:\n  SPU Block Size: Mega\n  SPU MMIO Delay: 250\nVideo:\n  Write Color Buffers: true\n");
        return (install, game, target, folder);
    }

    // The recommendation the local store produces from a Config API override.
    private static WikiRec SyncedRec() =>
        new(Serial, "Midnight Club: Los Angeles",
            [.. Five.Select(row => new CfgChg(row.Section, row.Key, row.Value, row.WikiKey, null, RecPol.Classify(row.WikiKey, row.Value, null)) { Origin = RecOrigin.Sync })]);

    // Only the three keys build 20204 declares.
    private static WikiRec DeclaredByOlderRec() =>
        SyncedRec() with { Changes = [.. SyncedRec().Changes.Where(change => change.Key is not ("Emulate BD-ROM Read Speed" or "SPU MMIO Delay Enabled"))] };

    private static CfgEntry Item(CfgPlan plan, string key) => plan.Items.Single(item => item.Key == key);

    // A refusal must come from the build gate, not from another validation
    // that throws the same exception type.
    private static void Refused(Action action, string message) =>
        Refused(action, "is not proven to support", message);

    // The plan passed; the installed RPCS3 read at the write did not.
    private static void RefusedNow(Action action, string message) =>
        Refused(action, "RPCS3 changed after this plan was made", message);

    private static void Refused(Action action, string reason, string message)
    {
        try
        {
            action();
        }
        catch (InvalidOperationException exception) when (exception.Message.Contains(reason, StringComparison.Ordinal))
        {
            return;
        }

        throw new InvalidOperationException(message);
    }

    private static void PlanStates(string root)
    {
        var env = Env(root, "Plan");
        var supported = new PlanService().BuildCfg(env.Install, env.Game, SyncedRec(), build: Current);
        Assert(supported.RuntimeBuild == Current,
            "The plan records the build identity it was built for.");
        Assert(supported.Items.Count == 5 &&
               supported.Items.All(item => item.IsAction && item.IsDiff && !item.IsSel && item.State == RecState.Manual),
            "On a supporting build each synced key is offered for review, never selected automatically.");
        Assert(Item(supported, "Emulate HDD Read Speed").CurVal == "false" &&
               Item(supported, "MFC Commands Shuffling Limit").CurVal == "0" &&
               Item(supported, "MFC Commands Shuffling Limit").DefVal == "0",
            "Preview shows RPCS3's built-in default as the current value.");

        var older = new PlanService().BuildCfg(env.Install, env.Game, SyncedRec(), build: Older);
        foreach (var key in new[] { "Emulate BD-ROM Read Speed", "SPU MMIO Delay Enabled" })
        {
            var item = Item(older, key);
            Assert(item.State == RecState.Blocked && !item.IsAction && !item.IsSel &&
                   item.StateIt.Decision is { Action: SettingAction.Blocked } decision &&
                   decision.Reasons.SequenceEqual(["Rpcs3Build:Mismatch"]),
                $"{key} must be blocked on build 20204 with a build-scope mismatch reason.");
        }

        // PartialConfig at plan time: while BD-ROM and SPU MMIO cannot be
        // written, the game's other synced values are held too, so RPCS3's
        // database config is not dropped for a partial custom config.
        foreach (var key in new[] { "Emulate HDD Read Speed", "Disable Blit Engine Upscaling", "MFC Commands Shuffling Limit" })
        {
            var item = Item(older, key);
            Assert(item.State == RecState.Blocked && !item.IsAction &&
                   item.StateIt.Decision!.Reasons.SequenceEqual(["Rpcs3Build:Mismatch"]),
                $"{key} must be held on build 20204 while a sibling synced key is unsupported.");
        }

        var declared = new PlanService().BuildCfg(env.Install, env.Game, DeclaredByOlderRec(), build: Older);
        Assert(declared.Items.Count == 3 && declared.Items.All(item => item.IsAction && !item.IsSel),
            "Keys build 20204 declares stay reviewable on it when no synced sibling is unsupported.");

        var mixed = SyncedRec() with { Changes = [.. SyncedRec().Changes, new CfgChg("Video", "Write Color Buffers", "false", "write color buffers", null, RecRisk.Rec)] };
        Assert(Item(new PlanService().BuildCfg(env.Install, env.Game, mixed, build: Older), "Write Color Buffers").IsAction,
            "A Wiki recommendation is not held by the synced-sibling rule.");

        foreach (var build in new Rpcs3RuntimeBuild?[] { null, PartialIdentity, OtherBranch })
        {
            var unknown = new PlanService().BuildCfg(env.Install, env.Game, SyncedRec(), build: build);
            Assert(unknown.Items.All(item => item.State == RecState.Blocked && !item.IsAction &&
                                             item.StateIt.Decision!.Reasons.SequenceEqual(["Rpcs3Build:Unknown"])),
                "Without an Exact master identity every gated key is blocked as unproven.");
        }

        Assert(new PlanService().BuildCfg(env.Install, env.Game, DbConfigLayerT.Rec(), build: null)
                   .Items.Single(item => item.Key == "Read Depth Buffer").IsAction,
            "An ungated recommendation stays actionable with an unknown build (existing behaviour).");
    }

    private static void ApplyAndRestore(string root)
    {
        var env = Env(root, "Apply");
        var original = File.ReadAllBytes(env.Target);
        var plan = new PlanService().BuildCfg(env.Install, env.Game, SyncedRec(), build: Current);
        var result = new ConfigApplyService().Apply(plan, [.. plan.Items.Select(item => item.Change)], Path.Combine(env.Root, "bkp"));

        foreach (var (section, key, value, _) in Five)
        {
            Assert(R3Yaml.ReadVal(env.Target, section, key) == value,
                $"Re-read after the write must show {section}/{key} = {value}.");
        }

        var text = File.ReadAllText(env.Target);
        Assert(R3Yaml.ReadVal(env.Target, "Core", "SPU MMIO Delay") == "250" &&
               R3Yaml.ReadVal(env.Target, "Core", "SPU Block Size") == "Mega" &&
               R3Yaml.ReadVal(env.Target, "Video", "Write Color Buffers") == "true",
            "The user's companion SPU MMIO Delay and unrelated settings must be preserved.");
        Assert(text.Contains("VFS:", StringComparison.Ordinal) &&
               text.Contains("Emulate BD-ROM Read Speed: true", StringComparison.Ordinal) &&
               text.Contains("MFC Commands Shuffling Limit: 1", StringComparison.Ordinal),
            "The YAML must carry the RPCS3 section and key names with RPCS3's serialized values.");

        var reread = new PlanService().BuildCfg(env.Install, env.Game, SyncedRec(), build: Current);
        Assert(reread.Items.All(item => item.State == RecState.Applied && !item.IsDiff),
            "A plan rebuilt after the write must read every value back as applied.");

        new BackupService().Restore(result.Backup);
        Assert(File.ReadAllBytes(env.Target).SequenceEqual(original),
            "Restoring the backup must return the exact original custom config bytes.");

        // Remove stays available on any build: deleting a key RPCS3 may not
        // know can only make the custom config valid again.
        File.WriteAllText(env.Target, "VFS:\n  Emulate BD-ROM Read Speed: true\nCore:\n  SPU MMIO Delay: 250\n");
        var old = new PlanService().BuildCfg(env.Install, env.Game, SyncedRec(), build: Older);
        var bd = Item(old, "Emulate BD-ROM Read Speed");
        Assert(bd.State == RecState.Blocked && !bd.IsDiff && !bd.IsAction && bd.HasCustomOverride,
            "On build 20204 an existing BD-ROM key is shown as present but blocked, never as applied.");
        new ConfigApplyService().Remove(old, [bd.Change], Path.Combine(env.Root, "bkp-remove"));
        Assert(R3Yaml.ReadVal(env.Target, "VFS", "Emulate BD-ROM Read Speed") is null &&
               R3Yaml.ReadVal(env.Target, "Core", "SPU MMIO Delay") == "250",
            "Removing a gated key works on an older build and keeps the companion value.");
    }

    private static string Sha(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));

    private static void WriteBoundaryRefusals(string root)
    {
        var env = Env(root, "Refuse");
        var before = Sha(env.Target);
        var backupRoot = Path.Combine(env.Root, "bkp");

        foreach (var build in new Rpcs3RuntimeBuild?[] { Older, null, PartialIdentity, OtherBranch })
        {
            var plan = new PlanService().BuildCfg(env.Install, env.Game, SyncedRec(), build: build);
            var bd = Item(plan, "Emulate BD-ROM Read Speed").Change;
            Refused(
                () => new ConfigApplyService().Apply(plan, [bd], backupRoot),
                "The write boundary must refuse a key the installed build is not proven to declare, even when a caller skips IsAction.");
            Assert(Sha(env.Target) == before && !Directory.Exists(backupRoot),
                "A refused write changes no file and leaves no backup.");
        }

        Refused(
            () => Rpcs3SettingSupport.EnsureWritable([new CfgChg("Video", "Write Color Buffers", "true", "write color buffers", null, RecRisk.Rec), Five.Select(row => new CfgChg(row.Section, row.Key, row.Value, row.WikiKey, null, RecRisk.Unknown)).Last()], Older),
            "One unsupported key refuses the whole write, as RPCS3 would reject the whole file.");
        Rpcs3SettingSupport.EnsureWritable([new CfgChg("Video", "Write Color Buffers", "true", "write color buffers", null, RecRisk.Rec)], null);
    }

    // The same stored recommendation reaching two RPCS3 installs: the build of
    // each install decides, at plan and at write time.
    private static void BuildSwitch(string root)
    {
        var newer = Env(root, "SwitchNew");
        var older = Env(root, "SwitchOld");
        var rec = SyncedRec();
        var newPlan = new PlanService().BuildCfg(newer.Install, newer.Game, rec, build: Current);
        new ConfigApplyService().Apply(newPlan, [.. newPlan.Items.Select(item => item.Change)], Path.Combine(newer.Root, "bkp"));
        Assert(R3Yaml.ReadVal(newer.Target, "Core", "SPU MMIO Delay Enabled") == "true",
            "The supporting install receives SPU MMIO Delay Enabled.");

        var oldPlan = new PlanService().BuildCfg(older.Install, older.Game, rec, build: Older);
        var oldBefore = Sha(older.Target);
        Refused(
            () => new ConfigApplyService().Apply(oldPlan, [.. newPlan.Items.Select(item => item.Change)], Path.Combine(older.Root, "bkp")),
            "Changes reviewed for one install must not reach an older install.");
        Assert(Sha(older.Target) == oldBefore, "The older install's custom config is unchanged.");

        Assert(oldPlan.Items.All(item => !item.IsAction),
            "With BD-ROM and SPU MMIO unsupported, the older install is offered none of the game's synced values.");
        var declaredPlan = new PlanService().BuildCfg(older.Install, older.Game, DeclaredByOlderRec(), build: Older);
        var allowed = declaredPlan.Items.Where(item => item.IsAction).Select(item => item.Change).ToArray();
        new ConfigApplyService().Apply(declaredPlan, allowed, Path.Combine(older.Root, "bkp-allowed"));
        Assert(R3Yaml.ReadVal(older.Target, "VFS", "Emulate HDD Read Speed") == "true" &&
               R3Yaml.ReadVal(older.Target, "VFS", "Emulate BD-ROM Read Speed") is null &&
               R3Yaml.ReadVal(older.Target, "Core", "SPU MMIO Delay Enabled") is null,
            "On the older install only the keys its build declares are written.");

        // The newer install after a downgrade: the existing key is shown as
        // blocked (that build rejects the file), never as applied, and
        // nothing new is written for it.
        var downgraded = new PlanService().BuildCfg(newer.Install, newer.Game, rec, build: Older);
        Assert(Item(downgraded, "SPU MMIO Delay Enabled").State == RecState.Blocked &&
               !Item(downgraded, "SPU MMIO Delay Enabled").IsAction &&
               Item(downgraded, "SPU MMIO Delay Enabled").HasCustomOverride,
            "After switching to an older build the existing value is shown as blocked, not applied or offered.");
    }

    private static Rpcs3BuildIdentity Identity(string logPath, DateTimeOffset logTime) =>
        new("0.0.43-20663-0ca5eb0e", 20663, "0ca5eb0e", "Alpha", "master", "x86_64", Rpcs3BuildIdentityState.Exact,
            [new Rpcs3BuildEvidence(Rpcs3BuildEvidenceKind.RuntimeLogBanner, logPath, logTime, "0.0.43-20663-0ca5eb0e", 20663, "0ca5eb0e", "Alpha", "master", "x86_64")]);

    // AppFlow derives the plan's build from RPCS3.log; a log older than the
    // install's rpcs3.exe does not prove that exe's build.
    private static void StaleIdentity(string root)
    {
        var env = Env(root, "Stale");
        var log = Path.Combine(env.Root, "log", "RPCS3.log");
        File.WriteAllBytes(env.Install.ExePath, [0x4D, 0x5A]);
        var exeTime = new DateTimeOffset(File.GetLastWriteTimeUtc(env.Install.ExePath), TimeSpan.Zero);

        var fresh = Rpcs3SettingSupport.ForInstall(Identity(log, exeTime.AddMinutes(5)), env.Install.ExePath);
        Assert(fresh is { IdentityPredatesExe: false } && At("Core/SPU MMIO Delay Enabled", fresh) == EvidenceScopeMatch.Match,
            "A log written after the exe proves the exe's build.");

        var stale = Rpcs3SettingSupport.ForInstall(Identity(log, exeTime.AddMinutes(-5)), env.Install.ExePath);
        Assert(stale is { IdentityPredatesExe: true, IsExact: true } &&
               Rpcs3SettingSupport.GatedKeys.Keys.All(path => At(path, stale) == EvidenceScopeMatch.Unknown) &&
               At("Video/Write Color Buffers", stale) == EvidenceScopeMatch.Match,
            "A log older than the exe makes every gated key Unknown and leaves ungated keys alone.");

        var missingExe = Rpcs3SettingSupport.ForInstall(Identity(log, exeTime), Path.Combine(env.Root, "missing.exe"));
        Assert(missingExe is { IdentityPredatesExe: true } &&
               Rpcs3SettingSupport.ForInstall(Rpcs3BuildIdentity.Unavailable(), env.Install.ExePath) is null &&
               Rpcs3SettingSupport.ForInstall(null, env.Install.ExePath) is null,
            "A missing exe or no identity never proves support.");

        var plan = new PlanService().BuildCfg(env.Install, env.Game, SyncedRec(), build: stale);
        Assert(plan.Items.All(item => item.State == RecState.Blocked && item.StateIt.Decision!.Reasons.SequenceEqual(["Rpcs3Build:Unknown"])),
            "A stale identity blocks the gated keys at plan time.");
        var before = Sha(env.Target);
        Refused(
            () => new ConfigApplyService().Apply(plan, [plan.Items[0].Change], Path.Combine(env.Root, "bkp")),
            "A stale identity must be refused at the write boundary.");
        Assert(Sha(env.Target) == before, "A refused stale-identity write changes nothing.");
    }

    // GameSetupUseCase writes the custom config through its own transaction;
    // its Preview and Apply must refuse a gated key the same way.
    private static void GameSetupBoundary(string root)
    {
        var env = Env(root, "Setup");
        File.WriteAllBytes(env.Install.ExePath, [0x4D, 0x5A]); // the mutation guard needs an install with an exe
        var setup = AppComposition.Build(new Rpcs3MutationGuard(() => false)).GameSetup;
        var catalog = RecSvc.FromRec(
            "RPCS3 Config API (synthetic)",
            "2026-12-15",
            [SyncedRec()],
            Now,
            new string('e', 64));
        var spu = SyncedRec().Changes.Single(change => change.Key == "SPU MMIO Delay Enabled");
        var before = Sha(env.Target);

        foreach (var build in new Rpcs3RuntimeBuild?[] { Older, null })
        {
            var plan = setup.Build(env.Install, env.Game, catalog, new PatCat("1.2", []), build: build);
            Assert(plan.BaseConfiguration.RuntimeBuild == build,
                "The Game Setup plan carries the build it was built for.");
            // The planner offers only actionable items, so the blocked key
            // becomes a conflict before any YAML is prepared.
            var held = setup.Preview(plan, new GameSetupSelection([spu], []));
            Assert(!held.CanApply && held.Conflicts.Count > 0 &&
                   held.EffectiveSettings.All(change => change.Key != spu.Key),
                "Game Setup must not offer a gated key the build is not proven to declare.");
            Assert(Sha(env.Target) == before, "A held Game Setup preview changes nothing.");
        }

        var supported = setup.Build(env.Install, env.Game, catalog, new PatCat("1.2", []), build: Current);
        // Second layer: a plan whose items were judged for another build must
        // still be refused where the preview prepares the YAML.
        var swapped = supported with { BaseConfiguration = supported.BaseConfiguration with { RuntimeBuild = Older } };
        Refused(
            () => setup.Preview(swapped, new GameSetupSelection([spu], [])),
            "Game Setup preview must refuse a gated key at the YAML boundary.");
        Assert(Sha(env.Target) == before, "A refused Game Setup preview changes nothing.");
        var preview = setup.Preview(supported, new GameSetupSelection([spu], []));
        var downgraded = setup.Build(env.Install, env.Game, catalog, new PatCat("1.2", []), build: Older);
        Refused(
            () => setup.Apply(env.Install, preview with { Plan = preview.Plan with { BaseConfiguration = downgraded.BaseConfiguration } }),
            "Game Setup apply must re-check the build at the write.");
        Assert(Sha(env.Target) == before, "A refused Game Setup apply changes nothing.");

        // The plan says build 20663; RPCS3 was replaced since the review.
        InstallBuild(env.Install, Older);
        RefusedNow(
            () => setup.Apply(env.Install, preview),
            "Game Setup apply must ask the installed RPCS3 again, not only the reviewed plan.");
        Assert(Sha(env.Target) == before, "A refused downgraded Game Setup apply changes nothing.");

        // Replaced between the first check and the commit.
        InstallBuild(env.Install, Current);
        RefusedNow(
            () => setup.Apply(env.Install, preview, (phase, _, _) =>
            {
                if (phase == PatPhase.Commit)
                {
                    InstallBuild(env.Install, Older);
                }
            }),
            "Game Setup must ask the installed RPCS3 again at the commit.");
        Assert(Sha(env.Target) == before, "A Game Setup commit refused by the installed build changes nothing.");

        InstallBuild(env.Install, Current);
        setup.Apply(env.Install, preview);
        Assert(R3Yaml.ReadVal(env.Target, "Core", "SPU MMIO Delay Enabled") == "true" &&
               R3Yaml.ReadVal(env.Target, "Core", "SPU MMIO Delay") == "250",
            "Game Setup writes the key on a supporting build and keeps the companion value.");
    }

    // The installed RPCS3 as the probe sees it: an exe and a log written after
    // it whose banner names the build.
    private static void InstallBuild(Rpcs3InstallDescriptor install, Rpcs3RuntimeBuild build)
    {
        File.WriteAllBytes(install.ExePath, [0x4D, 0x5A]);
        var log = Path.Combine(install.RootPath, "log", "RPCS3.log");
        Directory.CreateDirectory(Path.GetDirectoryName(log)!);
        File.WriteAllText(log, $"RPCS3 v{build.Version}-{build.BuildNumber}-{build.Commit![..8]} Alpha | {build.Branch}\n");
        File.SetLastWriteTimeUtc(log, File.GetLastWriteTimeUtc(install.ExePath).AddSeconds(1));
        Assert(Rpcs3RuntimeBuild.From(new Rpcs3BuildIdentityProbe().Probe(install)) is { IsExact: true } live &&
               live.BuildNumber == build.BuildNumber && live.Branch == build.Branch,
            "The fixture log must prove the build it names.");
    }

    // The settings tab path: a plan reviewed on one RPCS3 is applied after the
    // install was replaced, lost its log, or got a newer exe than its log.
    private static void InstalledAtApply(string root)
    {
        var env = Env(root, "Installed");
        InstallBuild(env.Install, Current);
        var plan = new PlanService().BuildCfg(env.Install, env.Game, SyncedRec(), build: Current);
        var gated = new[] { Item(plan, "SPU MMIO Delay Enabled").Change };
        var useCase = new ConfigUseCase(new PlanService(), new ConfigApplyService(), new Rpcs3MutationGuard(() => false));
        var before = Sha(env.Target);

        void StillRefused(string why)
        {
            RefusedNow(() => useCase.Apply(plan, gated, env.Install), why);
            Assert(Sha(env.Target) == before, $"A refused write changes nothing: {why}");
        }

        InstallBuild(env.Install, Older);
        StillRefused("A build that predates the key refuses a plan reviewed on a newer one.");
        InstallBuild(env.Install, OtherBranch);
        StillRefused("A branch build has no comparable number.");
        InstallBuild(env.Install, Current);
        File.SetLastWriteTimeUtc(env.Install.ExePath, DateTime.UtcNow.AddMinutes(5));
        StillRefused("An exe newer than its log is not proven to be the build the log names.");
        InstallBuild(env.Install, Current);
        File.Delete(Path.Combine(env.Install.RootPath, "log", "RPCS3.log"));
        StillRefused("Without a log the installed build is unknown.");

        // A setting every build knows needs no build and still goes through.
        var plain = new PlanService().BuildCfg(env.Install, env.Game, DbConfigLayerT.Rec(), build: null);
        useCase.Apply(plain, [Item(plain, "Read Depth Buffer").Change], env.Install);
        Assert(R3Yaml.ReadVal(env.Target, "Video", "Read Depth Buffer") is not null &&
               R3Yaml.ReadVal(env.Target, "Core", "SPU MMIO Delay Enabled") is null,
            "An ungated setting is written without a build identity.");

        InstallBuild(env.Install, Current);
        var fresh = new PlanService().BuildCfg(env.Install, env.Game, SyncedRec(), build: Current);
        useCase.Apply(fresh, [Item(fresh, "SPU MMIO Delay Enabled").Change], env.Install);
        Assert(R3Yaml.ReadVal(env.Target, "Core", "SPU MMIO Delay Enabled") == "true",
            "The same key is written when the installed build still declares it.");

        // Removing a key only makes the file valid for more builds.
        InstallBuild(env.Install, Older);
        var applied = new PlanService().BuildCfg(env.Install, env.Game, SyncedRec(), build: Older);
        useCase.Remove(applied, [Item(applied, "SPU MMIO Delay Enabled").Change], env.Install);
        Assert(R3Yaml.ReadVal(env.Target, "Core", "SPU MMIO Delay Enabled") is null,
            "Remove stays available after a downgrade.");
    }

    private static void ConfigApiMerge()
    {
        var baseline = RecSvc.Load(Path.Combine(Root(), "App", "Data", "cat.json"));
        var fixture = File.ReadAllBytes(Path.Combine(Root(), "Tst", "Fixtures", "RecSync", "config-api-v1.json"));
        var full = ConfigApiParser.Parse(fixture);
        var serials = full.Games
            .Where(game => baseline.Find(game.Serial) is { Binding: WikiGameIdRole.Primary } &&
                           game.Settings.All(setting => WikiSvc.TryGetSyncTarget(setting.Section, setting.Key, out _)))
            .Select(game => game.Serial)
            .Take(2)
            .ToArray();
        Assert(serials.Length == 2, "The fixture needs two fully supported Primary games.");

        byte[] Body(string added, string partial)
        {
            var json = JsonNode.Parse(fixture)!.AsObject();
            var games = json["games"]!.AsObject();
            games[serials[0]] = new JsonObject { ["config"] = games[serials[0]]!["config"]!.GetValue<string>() + added };
            games[serials[1]] = new JsonObject { ["config"] = games[serials[1]]!["config"]!.GetValue<string>() + partial };
            return Encoding.UTF8.GetBytes(json.ToJsonString());
        }

        var snapshot = ConfigApiParser.Parse(Body(
            "\nVFS:\n  Emulate HDD Read Speed: true\n  Emulate BD-ROM Read Speed: true\nCore:\n  MFC Commands Shuffling Limit: 1\n  SPU MMIO Delay Enabled: true",
            "\nVideo:\n  Allow Blit Engine Upscaling: true"));
        var merged = RecSyncMerge.ApplyConfigApi(baseline, RecSyncStoreData.Empty(baseline.Info.SrcHash, baseline.Info.DataVer), snapshot, Now);

        var effective = RecSyncMerge.BuildEffective(baseline, merged.Store).Find(serials[0])!;
        foreach (var (section, key, value) in new[] { ("VFS", "Emulate HDD Read Speed", "true"), ("VFS", "Emulate BD-ROM Read Speed", "true"), ("Core", "MFC Commands Shuffling Limit", "1"), ("Core", "SPU MMIO Delay Enabled", "true") })
        {
            Assert(effective.Changes.Any(change => change.Section == section && change.Key == key && change.Value == value && change.Origin == RecOrigin.Sync) &&
                   merged.Applied.Any(change => change.Serial == serials[0] && change.Key == key) &&
                   merged.Quarantine.All(item => item.Key != key),
                $"A supported Config API value {section}/{key} = {value} must reach the local store, not quarantine.");
        }

        Assert(merged.Quarantine.Any(item => item.Serial == serials[1] && item.Key == "Allow Blit Engine Upscaling" && item.Reason == RecSyncReason.UnsupportedSetting) &&
               merged.Quarantine.Where(item => item.Serial == serials[1] && item.Key != "Allow Blit Engine Upscaling").All(item => item.Reason == RecSyncReason.PartialConfig) &&
               merged.Store.Overrides.All(item => item.Serial != serials[1]),
            "An unrelated unknown key (the removed Allow Blit Engine Upscaling) keeps UnsupportedSetting and PartialConfig protection.");

        var invalid = ConfigApiParser.Parse(Body("\nCore:\n  MFC Commands Shuffling Limit: 17", "\nVFS:\n  Emulate HDD Read Speed: yes"));
        var rejected = RecSyncMerge.ApplyConfigApi(baseline, RecSyncStoreData.Empty(baseline.Info.SrcHash, baseline.Info.DataVer), invalid, Now);
        string Reasons(string serial) => string.Join(", ", rejected.Quarantine.Where(item => item.Serial == serial).Select(item => $"{item.Key}={item.NewValue}:{item.Reason}")) +
                                         " | issues: " + string.Join(", ", invalid.Issues.Where(issue => issue.Serial == serial).Select(issue => issue.Detail));
        Assert(rejected.Quarantine.Any(item => item.Serial == serials[0] && item.Key == "MFC Commands Shuffling Limit" && item.Reason == RecSyncReason.InvalidValue),
            $"MFC Commands Shuffling Limit = 17 must be quarantined as InvalidValue ({Reasons(serials[0])}).");
        Assert(rejected.Quarantine.Any(item => item.Serial == serials[1] && item.Key == "Emulate HDD Read Speed" && item.Reason == RecSyncReason.InvalidValue),
            $"Emulate HDD Read Speed = yes must be quarantined as InvalidValue ({Reasons(serials[1])}).");
        Assert(rejected.Store.Overrides.All(item => !serials.Contains(item.Serial) || item.Key is not ("MFC Commands Shuffling Limit" or "Emulate HDD Read Speed")),
            "Out-of-domain values are never stored.");
    }

    private static void KnowledgeCorrections()
    {
        var catalog = Rpcs3KnowledgeCatalog.Parse(File.ReadAllBytes(Path.Combine(Root(), "App", "Data", Rpcs3KnowledgeCatalog.FileName)));
        var mfc = catalog.Document.Settings.Single(fact => fact.WikiKey == "delay each odd mfc command");
        Assert(mfc.DisplayName == "Delay Each Odd MFC Command" &&
               mfc.Evidence == Rpcs3KnowledgeGen.MfcLabelEvidence &&
               mfc.Evidence.Contains("Core/MFC Commands Shuffling Limit = 1", StringComparison.Ordinal) &&
               mfc.Evidence.Contains(Rpcs3SettingSupport.GatedKeys["Core/MFC Commands Shuffling Limit"].ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal) &&
               !mfc.DeclaredAtFrozenHead && mfc.LastChangeBuild is null && mfc.LastChangeCommit is null,
            "The MFC record must name the RPCS3 checkbox and its YAML key/value, and must not become a removal lifecycle.");
        Assert(catalog.Document.Settings.Count(fact => fact.Evidence == "NO_HISTORY_FOUND_UNDER_THIS_NAME") == 2,
            "Only the MFC record changed; the other settings keep their frozen evidence.");
    }

    private static string Root()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null && !File.Exists(Path.Combine(current.FullName, "R3Cfg.slnx")))
        {
            current = current.Parent;
        }

        return current?.FullName ?? throw new DirectoryNotFoundException("Repository root (R3Cfg.slnx) not found.");
    }
}
