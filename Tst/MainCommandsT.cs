using System.IO;
using System.Reflection;
using R3Config.Application;
using R3Config.Composition;
using R3Config.Mdl;
using R3Config.Svc;
using R3Config.Vm;
using static R3Config.Tests.TestAssert;

namespace R3Config.Tests;

// Buttons of the main window that write, through its view model and on real
// files: a refused question must change nothing, and a running RPCS3 must keep
// them disabled.
internal static class MainCommandsT
{
    public static void Run(string tempRoot)
    {
        Backups(Install(Path.Combine(tempRoot, "backup-commands")));
        Cheats(Install(Path.Combine(tempRoot, "cheat-commands")));
        Console.WriteLine("Backup and cheat commands of the main window PASS.");
    }

    private static void Backups(Rpcs3InstallDescriptor install)
    {
        var target = install.PatCfg;
        var service = new BackupService();
        const int extra = 2;
        for (var i = 0; i < BackupUseCase.DefaultRetentionCount + extra; i++)
        {
            File.WriteAllText(target, Activation("Cheat " + i));
            service.BuildBkp(Rpcs3AppPaths.BkpRoot(install), [target]);
        }

        File.WriteAllText(target, Activation("Now"));
        var state = new State();
        using var main = Open(install, state);
        Call(main, "LoadBkp");
        main.LoadR3Ui();

        string[] OnDisk() => [.. new BackupUseCase(service, new Rpcs3MutationGuard(() => false)).List(install).Select(item => item.DirPath)];
        var all = OnDisk();
        Assert(all.Length == BackupUseCase.DefaultRetentionCount + extra && main.Advanced.Backups.Count == all.Length,
            "Every backup on the disk must be listed.");

        // Running: nothing can be asked, let alone done.
        state.Running = true;
        main.LoadR3Ui();
        Assert(!main.RstCmd.CanRun(null) && !main.DelBkpCmd.CanRun(null) && !main.CleanBkpCmd.CanRun(null),
            "A running RPCS3 must disable restore, delete and clean-up.");
        state.Running = false;
        main.LoadR3Ui();
        Assert(main.RstCmd.CanRun(null) && main.DelBkpCmd.CanRun(null) && main.CleanBkpCmd.CanRun(null),
            "Restore, delete and clean-up must be offered when RPCS3 is closed.");

        // No: every file stays as it is.
        main.DelBkpCmd.Execute(null);
        main.CleanBkpCmd.Execute(null);
        main.RstCmd.Execute(null);
        Assert(state.Asked == 3 && OnDisk().SequenceEqual(all) && File.ReadAllText(target) == Activation("Now"),
            "A refused question must delete and restore nothing.");

        // Yes: only the selected backup goes.
        state.Answer = true;
        var picked = main.Advanced.Backups[3];
        main.Advanced.SelBkp = picked;
        main.DelBkpCmd.Execute(null);
        Assert(OnDisk().SequenceEqual(all.Where(path => path != picked.DirPath)) &&
               main.Advanced.Backups.All(item => item.DirPath != picked.DirPath),
            "Delete must remove the selected backup alone, on the disk and in the list.");

        // Clean-up removes the oldest beyond the limit and is then disabled.
        var newest = OnDisk().Take(BackupUseCase.DefaultRetentionCount).ToArray();
        main.CleanBkpCmd.Execute(null);
        Assert(OnDisk().SequenceEqual(newest) && !main.CleanBkpCmd.CanRun(null),
            "Clean-up must keep the newest backups and then have nothing left to do.");

        // Restore puts the chosen state back.
        main.Advanced.SelBkp = main.Advanced.Backups[^1];
        var saved = File.ReadAllText(main.Advanced.SelBkp.Files.Single().BkpPath);
        main.RstCmd.Execute(null);
        Assert(saved.Contains("Cheat ", StringComparison.Ordinal) && File.ReadAllText(target) == saved,
            "Restore must write the chosen backup's content.");

        // A backup folder of the old name is never deleted from here.
        main.Advanced.LoadBkp([picked with { IsLegacy = true }]);
        Assert(main.RstCmd.CanRun(null) && !main.DelBkpCmd.CanRun(null) && !main.CleanBkpCmd.CanRun(null),
            "An old-format backup may be restored but not deleted.");
    }

    // One cheat of the shipped library: enabled, disabled and removed.
    private static void Cheats(Rpcs3InstallDescriptor install)
    {
        var library = new ReadSvc().Read(BundledCheatPatchService.GetBndl(AppContext.BaseDirectory), PatSrc.Artemis);
        var cheat = library.Catalog.Entries.First(entry =>
            entry.HashKind == HashKind.Ppu && entry.Patches.Count == 0 && !string.IsNullOrWhiteSpace(entry.PatVer) &&
            entry.GameTgt.Count == 1 && entry.GameTgt[0].Versions.Count == 1 && !PatVer.IsAll(entry.GameTgt[0].Versions[0]));
        var target = cheat.GameTgt[0];
        var managed = BundledCheatPatchService.GetPath(install.PatPath, target.Serial);
        var state = new State();
        using var main = Open(install, state);

        // Not in RPCS3's own list, so no question about starting it follows.
        var game = new Rpcs3GameDescriptor(target.Serial, target.Title, Path.Combine(install.RootPath, "game"), target.Versions[0], cheat.Hash, null);
        main.GameList.SelGame = new GameVm(
            game, null, new RecSum(target.Serial, 0, 0, 0, 0, 0, 0, []), target.Serial, target.Title, false);
        Call(main, "LoadPat");
        Call(main, "MakePrev");
        main.LoadR3Ui();

        PatItVm Row() => main.Preview.ChtItems.Single(item =>
            item.Match.Patch.Title == cheat.Title && item.Match.Patch.Hash.Equals(cheat.Hash, StringComparison.OrdinalIgnoreCase));
        bool Enabled() => File.Exists(install.PatCfg) && new CfgRead().ReadSnap(install.PatCfg).IsOn(new PatPlnr().Build3(Row().Match)!);

        Row().IsSel = true;
        state.Running = true;
        main.LoadR3Ui();
        Assert(!main.ChtOn.CanRun(null), "A running RPCS3 must disable enabling cheats.");
        state.Running = false;
        main.LoadR3Ui();
        Assert(main.ChtOn.CanRun(null), "A selected cheat that matches the game must be offered.");

        main.ChtOn.Execute(null);
        Assert(state.Asked == 1 && !File.Exists(managed) && !File.Exists(install.PatCfg), "A refused question must write no cheat.");

        state.Answer = true;
        main.ChtOn.Execute(null);
        Assert(File.Exists(managed) && Enabled() && Row() is { IsOn: true, Match.Patch.Source: PatSrc.ManagedArtemis } && state.Told.Count == 1,
            "Enabling must write the game's file, activate the cheat, show it as on and say so once.");
        var definition = File.ReadAllBytes(managed);

        Row().IsSel = true;
        state.Answer = false;
        main.ChtOff.Execute(null);
        Assert(Enabled(), "A refused question must leave the cheat on.");
        state.Answer = true;
        main.ChtOff.Execute(null);
        Assert(!Enabled() && !Row().IsOn && File.ReadAllBytes(managed).SequenceEqual(definition),
            "Disabling must only switch the cheat off and keep its definition.");

        Row().IsSel = true;
        state.Answer = false;
        main.ChtRemove.Execute(null);
        Assert(File.Exists(managed), "A refused question must keep the file.");
        state.Answer = true;
        main.ChtRemove.Execute(null);
        Assert(!File.Exists(managed) && Row().Match.Patch.Source == PatSrc.Artemis && state.Told.Count == 2,
            "Removing the only cheat must delete the game's file and offer the library's cheat again.");
        Assert(main.Advanced.Backups.Count == 3, $"Each of the three changes must leave a backup, found {main.Advanced.Backups.Count}.");
    }

    // What the user's side of the window does in a test.
    internal sealed class State
    {
        public bool Running { get; set; }
        public bool Answer { get; set; }
        public int Asked { get; set; }
        public List<string> Told { get; } = [];
    }

    internal static Rpcs3InstallDescriptor Install(string dir)
    {
        var root = Path.Combine(dir, "rpcs3");
        Directory.CreateDirectory(Path.Combine(root, "config"));
        Directory.CreateDirectory(Path.Combine(root, "patches"));
        File.WriteAllBytes(Path.Combine(root, "rpcs3.exe"), []);
        return Rpcs3InstallService.FromExe(Path.Combine(root, "rpcs3.exe"));
    }

    internal static MainVm Open(Rpcs3InstallDescriptor install, State state)
    {
        var main = new MainVm(
            new AppRuntimeServices(
                new AppFlow(AppComposition.Build(new Rpcs3MutationGuard(() => state.Running))),
                new SetSvc(Path.Combine(Path.GetDirectoryName(install.RootPath)!, "settings", "settings.json"))),
            isRpcs3Running: () => state.Running,
            confirm: (_, _) =>
            {
                state.Asked++;
                return state.Answer;
            },
            launchGame: (_, _) => throw new InvalidOperationException("Nothing is started here."),
            info: (message, _) => state.Told.Add(message));
        Set(main, "_install", install);
        Set(main, "_exePath", install.ExePath);
        return main;
    }

    private static void Call(MainVm main, string method) =>
        typeof(MainVm).GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(main, null);

    // Restore refuses a file that RPCS3 could not read, so these are real ones.
    private static string Activation(string cheat) =>
        "PPU-0123456789abcdef0123456789abcdef01234567:\n  " + cheat + ":\n    Backup Game:\n      BLUS97001:\n        01.00:\n          Enabled: true\n";

    private static void Set(MainVm main, string field, object value) =>
        typeof(MainVm).GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(main, value);
}
