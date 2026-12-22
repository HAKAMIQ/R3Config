using System.IO;
using System.Text;
using R3Config.Lang;
using R3Config.Mdl;
using R3Config.Svc;

namespace R3Config.Tests;

// Failure injection for R3Config's own local stores (P2 F02). Every case runs in
// an isolated temp folder; no RPCS3 file and no real LocalAppData file is used.
// The stores keep their different, reviewed semantics:
//   UiPrefs, SetSvc     swallow and trace write failures; the old file stays.
//   HCanDiscoveryStore  surfaces write failures; the old file stays.
//   RecSyncStore        surfaces write failures, keeps a last-known-good backup,
//                       recovers from it, and cleans its own temp files.
// RPCS3-file transactions have their own injection tests (commitFile/deleteFile
// hooks of PatchFileTransactionService); they are not repeated here.
internal static class LocalStoreFaultT
{
    public static void Run()
    {
        var root = Path.Combine(Path.GetTempPath(), "R3ConfigStoreFaults", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            AtomicWrites(Path.Combine(root, "atomic"));
            UiPrefsFaults(Path.Combine(root, "uiprefs"));
            SettingsFaults(Path.Combine(root, "settings"));
            DiscoveryStoreFaults(Path.Combine(root, "discovery"));
            RecSyncStoreFaults(Path.Combine(root, "recsync"));
        }
        finally
        {
            ClearReadOnly(root);
            Directory.Delete(root, recursive: true);
        }

        Console.WriteLine(
            "Local store failure injection PASS (UiPrefs, settings, H-Canary discovery, RecSync: " +
            "locked, read-only, temp creation failure, leftover temp, corrupt, oversized, failed replace, recovery).");
    }

    // The shared writer: the target is the old file or the new one, whatever
    // step fails, and the first failure is the one that is reported.
    private static void AtomicWrites(string folder)
    {
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, "data.bin");
        byte[] first = [1, 2, 3], second = [4, 5];
        foreach (var commit in new[] { AtomicCommit.Move, AtomicCommit.Replace })
        {
            File.Delete(path);
            AtomicFile.Write(path, first, commit);
            Check(File.ReadAllBytes(path).AsSpan().SequenceEqual(first), $"Atomic {commit}: a missing target is created.");

            string? staged = null;
            var stopped = Capture(() => AtomicFile.Write(path, second, commit, temp =>
            {
                staged = temp;
                Check(Path.GetDirectoryName(temp) == folder && File.ReadAllBytes(temp).AsSpan().SequenceEqual(second) &&
                      File.ReadAllBytes(path).AsSpan().SequenceEqual(first),
                    $"Atomic {commit}: the check sees the whole new file before the target changes.");
                throw new InvalidDataException("refused");
            }));
            Check(stopped is InvalidDataException { Message: "refused" } && staged is not null && !File.Exists(staged) &&
                  File.ReadAllBytes(path).AsSpan().SequenceEqual(first),
                $"Atomic {commit}: a refused file leaves the target and no temporary file.");

            // The temporary file cannot be deleted: the refusal is still what is reported.
            FileStream? held = null;
            var hidden = Capture(() => AtomicFile.Write(path, second, commit, temp =>
            {
                held = new FileStream(temp, FileMode.Open, FileAccess.Read, FileShare.Read);
                throw new InvalidDataException("refused");
            }));
            held?.Dispose();
            Check(hidden is InvalidDataException { Message: "refused" }, $"Atomic {commit}: a failed cleanup hid the reason ({hidden?.GetType().Name}).");
            foreach (var left in Directory.EnumerateFiles(folder, ".data.bin.*.tmp").ToArray())
            {
                File.Delete(left);
            }

            AtomicFile.Write(path, second, commit);
            Check(File.ReadAllBytes(path).AsSpan().SequenceEqual(second) && NoTemp(folder, "data.bin"), $"Atomic {commit}: the new content replaces the old.");
        }

        var backup = Path.Combine(folder, "data.bak");
        AtomicFile.Write(path, first, AtomicCommit.Replace, backup: backup);
        Check(File.ReadAllBytes(backup).AsSpan().SequenceEqual(second) && File.ReadAllBytes(path).AsSpan().SequenceEqual(first),
            "Atomic Replace: the old file becomes the backup.");
        Check(Capture(() => AtomicFile.Write(path, second, AtomicCommit.Move, backup: backup)) is ArgumentException &&
              Capture(() => AtomicFile.Write(Path.Combine(folder, "missing", "data.bin"), second, AtomicCommit.Move)) is DirectoryNotFoundException,
            "Atomic: a move keeps no backup, and a missing folder is not created.");
    }

    private static void UiPrefsFaults(string folder)
    {
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, "ui.json");

        Check(UiPrefs.LoadLang(path) == UiText.ArabLang, "UiPrefs: a missing file must load the Arabic default.");
        UiPrefs.SaveLang(UiText.EnLang, path);
        Check(UiPrefs.LoadLang(path) == UiText.EnLang, "UiPrefs: a saved language must load back.");
        var saved = File.ReadAllBytes(path);

        // Locked target: the replace fails, the failure is swallowed, the old file and no temp remain.
        using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            UiPrefs.SaveLang(UiText.ArabLang, path);
        }
        Check(File.ReadAllBytes(path).AsSpan().SequenceEqual(saved) && NoTemp(folder, "ui.json"),
            "UiPrefs: a locked ui.json must stay unchanged and leave no temporary file.");

        // Read-only target: the move over it is denied; same outcome.
        File.SetAttributes(path, FileAttributes.ReadOnly);
        UiPrefs.SaveLang(UiText.ArabLang, path);
        File.SetAttributes(path, FileAttributes.Normal);
        Check(File.ReadAllBytes(path).AsSpan().SequenceEqual(saved) && NoTemp(folder, "ui.json"),
            "UiPrefs: a read-only ui.json must stay unchanged and leave no temporary file.");

        // Temp creation failure: the parent "directory" is a file.
        var blocker = Path.Combine(folder, "blocker");
        File.WriteAllText(blocker, "x");
        UiPrefs.SaveLang(UiText.EnLang, Path.Combine(blocker, "ui.json"));
        Check(File.ReadAllText(blocker) == "x", "UiPrefs: an impossible target folder must fail without throwing or touching other files.");

        // Leftover temp from an interrupted write is ignored by load and does not block the next save.
        var leftover = Path.Combine(folder, $".ui.json.{Guid.NewGuid():N}.tmp");
        File.WriteAllText(leftover, "{\"lang\":\"ar-SA\"");
        Check(UiPrefs.LoadLang(path) == UiText.EnLang, "UiPrefs: a leftover temporary file must not be read.");
        UiPrefs.SaveLang(UiText.ArabLang, path);
        Check(UiPrefs.LoadLang(path) == UiText.ArabLang, "UiPrefs: a leftover temporary file must not block a later save.");
        File.Delete(leftover);

        // Corrupt and oversized files fail closed to the default.
        File.WriteAllText(path, "{\"lang\":");
        Check(UiPrefs.LoadLang(path) == UiText.ArabLang, "UiPrefs: corrupt JSON must fail closed to the default.");
        File.WriteAllText(path, "{\"lang\":\"en-US\",\"pad\":\"" + new string('x', 70 * 1024) + "\"}");
        Check(UiPrefs.LoadLang(path) == UiText.ArabLang, "UiPrefs: an oversized file must fail closed to the default.");
        File.WriteAllBytes(path, [0x7B, 0x22, 0x6C, 0x61, 0x6E, 0x67, 0x22, 0x3A, 0x22, 0xC3, 0x28, 0x22, 0x7D]);
        Check(UiPrefs.LoadLang(path) == UiText.ArabLang, "UiPrefs: invalid UTF-8 must fail closed to the default.");

        // Recovery: the next successful save replaces the corrupt file.
        UiPrefs.SaveLang(UiText.EnLang, path);
        Check(UiPrefs.LoadLang(path) == UiText.EnLang && NoTemp(folder, "ui.json"),
            "UiPrefs: a save after corruption must recover a valid file.");
    }

    private static void SettingsFaults(string folder)
    {
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, "settings.json");
        var service = new SetSvc(path);
        var exe = Path.Combine(folder, "rpcs3", "rpcs3.exe");
        service.Save(new AppSet(exe));
        var saved = File.ReadAllBytes(path);

        using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            service.Save(new AppSet(Path.Combine(folder, "other", "rpcs3.exe")));
        }
        Check(File.ReadAllBytes(path).AsSpan().SequenceEqual(saved) && NoTemp(folder, "settings.json"),
            "Settings: a locked settings.json must stay unchanged and leave no temporary file.");

        File.SetAttributes(path, FileAttributes.ReadOnly);
        service.Save(new AppSet(Path.Combine(folder, "other", "rpcs3.exe")));
        File.SetAttributes(path, FileAttributes.Normal);
        Check(File.ReadAllBytes(path).AsSpan().SequenceEqual(saved) && NoTemp(folder, "settings.json"),
            "Settings: a read-only settings.json must stay unchanged and leave no temporary file.");

        var leftover = Path.Combine(folder, $".settings.json.{Guid.NewGuid():N}.tmp");
        File.WriteAllText(leftover, "{");
        Check(service.Load().LastExe == Path.GetFullPath(exe), "Settings: a leftover temporary file must not be read.");
        File.Delete(leftover);

        var blocker = Path.Combine(folder, "blocker");
        File.WriteAllText(blocker, "x");
        new SetSvc(Path.Combine(blocker, "settings.json")).Save(new AppSet(exe));
        Check(File.ReadAllText(blocker) == "x", "Settings: an impossible target folder must fail without throwing.");
    }

    private static void DiscoveryStoreFaults(string folder)
    {
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, "hdis.json");
        var store = new HCanDiscoveryStore(path);
        var exe = Path.Combine(folder, "rpcs3", "rpcs3.exe");
        var game = Path.Combine(folder, "games", "BLUS30109");
        HCanHashBinding Binding(char ppu) => new(
            exe, "BLUS30109", "01.00", game,
            [new string(ppu, 40)], [],
            DateTime.UtcNow, DateTime.UtcNow.AddSeconds(-2), DateTime.UtcNow.AddSeconds(-1),
            new string('A', 64), Path.Combine(folder, "rpcs3", "log", "RPCS3.log"));
        string? SavedPpu() => store.LoadBinding(exe, "BLUS30109", "01.00", game)?.DetectedPpuHashes.SingleOrDefault();

        store.SaveBinding(Binding('1'), replaceExisting: true);
        Check(SavedPpu() == new string('1', 40), "Discovery store: a saved binding must load back.");

        Exception? locked;
        using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            locked = Capture(() => store.SaveBinding(Binding('2'), replaceExisting: true));
        }
        Check(locked is IOException or UnauthorizedAccessException or TimeoutException &&
              SavedPpu() == new string('1', 40) && NoTemp(folder, "hdis.json"),
            $"Discovery store: a locked store must surface the failure ({locked?.GetType().Name ?? "none"}), keep the old binding and leave no temporary file.");

        File.SetAttributes(path, FileAttributes.ReadOnly);
        var readOnly = Capture(() => store.SaveBinding(Binding('3'), replaceExisting: true));
        File.SetAttributes(path, FileAttributes.Normal);
        Check(readOnly is IOException or UnauthorizedAccessException &&
              SavedPpu() == new string('1', 40) && NoTemp(folder, "hdis.json"),
            $"Discovery store: a read-only store must surface the failure ({readOnly?.GetType().Name ?? "none"}) and keep the old binding.");

        var leftover = Path.Combine(folder, $".hdis.json.{Guid.NewGuid():N}.tmp");
        File.WriteAllText(leftover, "{");
        Check(SavedPpu() == new string('1', 40), "Discovery store: a leftover temporary file must not be read.");
        store.SaveBinding(Binding('4'), replaceExisting: true);
        Check(SavedPpu() == new string('4', 40), "Discovery store: a leftover temporary file must not block a later save.");
        File.Delete(leftover);
    }

    private static void RecSyncStoreFaults(string folder)
    {
        var store = new RecSyncStore(folder);
        var first = RecSyncStoreData.Empty("HASH-1", "2026-09-20");
        var second = RecSyncStoreData.Empty("HASH-2", "2026-09-21");
        store.Save(first);
        store.Save(second);
        var main = Path.Combine(folder, "store.json");
        Check(File.Exists(main), "RecSync store: the main file name is store.json.");
        string? Hash() => store.Load().Data?.BaselineHash;
        Check(Hash() == "HASH-2", "RecSync store: the last save must load back.");

        Exception? locked;
        using (new FileStream(main, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            locked = Capture(() => store.Save(RecSyncStoreData.Empty("HASH-3", "2026-09-22")));
        }
        Check(locked is IOException or UnauthorizedAccessException && Hash() == "HASH-2" && NoTemp(folder, "store.json"),
            $"RecSync store: a failed replace of a locked store must surface ({locked?.GetType().Name ?? "none"}), keep the last good data and leave no temporary file.");

        File.SetAttributes(main, FileAttributes.ReadOnly);
        var readOnly = Capture(() => store.Save(RecSyncStoreData.Empty("HASH-4", "2026-09-23")));
        File.SetAttributes(main, FileAttributes.Normal);
        Check(readOnly is IOException or UnauthorizedAccessException && Hash() == "HASH-2",
            $"RecSync store: a read-only store must surface the failure ({readOnly?.GetType().Name ?? "none"}) and keep the last good data.");

        // An interrupted write leaves a temp file; the next load removes it.
        var leftover = Path.Combine(folder, $".store.json.{Guid.NewGuid():N}.tmp");
        File.WriteAllText(leftover, "{");
        Check(Hash() == "HASH-2" && !File.Exists(leftover), "RecSync store: load must remove a leftover temporary file.");

        // Corrupt main store: recover the last-known-good backup and keep the corrupt copy aside.
        File.WriteAllText(main, "{ not json", Encoding.UTF8);
        var recovered = store.Load();
        Check(recovered.Health == RecSyncStoreHealth.RecoveredFromBackup && recovered.Data?.BaselineHash == "HASH-1",
            $"RecSync store: a corrupt main store must recover from the backup (health {recovered.Health}).");

        // Recovery completes with the next save.
        store.Save(RecSyncStoreData.Empty("HASH-5", "2026-09-24"));
        Check(store.Load() is { Health: RecSyncStoreHealth.Loaded, Data.BaselineHash: "HASH-5" },
            "RecSync store: a save after recovery must load as a healthy store.");
    }

    private static bool NoTemp(string folder, string fileName) =>
        !Directory.EnumerateFiles(folder, $".{fileName}.*.tmp").Any();

    private static Exception? Capture(Action action)
    {
        try
        {
            action();
            return null;
        }
        catch (Exception ex)
        {
            return ex;
        }
    }

    private static void ClearReadOnly(string root)
    {
        foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
        {
            File.SetAttributes(file, FileAttributes.Normal);
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }
}
