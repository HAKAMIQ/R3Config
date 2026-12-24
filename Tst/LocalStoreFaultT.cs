using System.IO;
using System.Text;
using R3Config.Lang;
using R3Config.Mdl;
using R3Config.Svc;
using R3Config.Svc.Discovery;

namespace R3Config.Tests;

// Failure injection for R3Config's own local stores (P2 F02). Every case runs in
// an isolated temp folder; no RPCS3 file and no real LocalAppData file is used.
// The stores keep their different, reviewed semantics:
//   UiPrefs, SetSvc     swallow and trace write failures; the old file stays.
//   HCanDiscoveryStore  surfaces write failures; the old file stays.
//   PointerChainStore   surfaces failures; a damaged file is set aside.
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
            PointerChainFaults(Path.Combine(root, "chains"));
        }
        finally
        {
            ClearReadOnly(root);
            Directory.Delete(root, recursive: true);
        }

        Console.WriteLine(
            "Local store failure injection PASS (UiPrefs, settings, H-Canary discovery, RecSync, pointer chains: " +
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

    private static void PointerChainFaults(string folder)
    {
        const CheatProvenance Provenance = CheatProvenance.SyntheticFixture;
        var game = new GuestGameKey("BLUS30001", "01.00", new string('a', 40));
        var store = new PointerChainStore(folder);
        var path = store.PathOf(game, Provenance);
        string Boot(int number) => number.ToString("X64", System.Globalization.CultureInfo.InvariantCulture);
        GuestPointerChain Chain(int number) => new(GuestPointerWidth.Bits32, (uint)number * 4, [0x20, -8, number]);
        PointerChainBook Load(out bool damaged) => store.Load(game, Provenance, out damaged);

        var book = Load(out var bad);
        Check(!bad && book.Count == 0 && !Directory.Exists(folder), "Pointer chains: a missing file is an empty book, and reading creates nothing.");
        Check(book.Add(Boot(1), [Chain(1), Chain(2)]) && !book.Add(Boot(1), [Chain(1)]) && book.OfOtherBoots(Boot(1)).Count == 0,
            "Pointer chains: one boot never confirms itself.");
        Check(book.Add(Boot(2), [Chain(1)]) && book.OfOtherBoots(Boot(2)).Count == 2 && book.Chains.Count(item => item.Confirmed) == 1,
            "Pointer chains: a second boot confirms what it found again.");
        store.Save(book);
        var saved = File.ReadAllBytes(path);
        string Text(PointerChainBook from) => string.Join('|', from.Chains.Select(item => $"{PointerChainBook.KeyOf(item.Chain)} {item.First} {item.Last} {item.Boots}"));
        Check(Text(Load(out bad)) == Text(book) && !bad, "Pointer chains: a saved book loads back in its order.");

        // What cannot be written or read now is an error, and the old file stays.
        using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Check(Capture(() => store.Save(book)) is IOException or UnauthorizedAccessException && Capture(() => Load(out _)) is IOException,
                "Pointer chains: a locked file must be reported.");
        }

        File.SetAttributes(path, FileAttributes.ReadOnly);
        Check(Capture(() => store.Save(book)) is IOException or UnauthorizedAccessException, "Pointer chains: a read-only file must be reported.");
        File.SetAttributes(path, FileAttributes.Normal);
        Check(File.ReadAllBytes(path).AsSpan().SequenceEqual(saved) && NoTemp(folder, Path.GetFileName(path)),
            "Pointer chains: a failed save leaves the old file and no temporary one.");

        // Every changed file is refused as a whole and set aside.
        var good = Encoding.UTF8.GetString(saved);
        string Swap(string from, string to) => good.Contains(from, StringComparison.Ordinal)
            ? good.Replace(from, to, StringComparison.Ordinal) : throw new InvalidOperationException("The saved form changed: " + from);
        (string Name, string Text)[] changed =
        [
            ("cut short", good[..(good.Length / 2)]),
            ("empty", string.Empty),
            ("null", "null"),
            ("another format", Swap("\"Format\":1", "\"Format\":2")),
            ("another serial", Swap("BLUS30001", "BLUS30002")),
            ("another version", Swap("01.00", "01.01")),
            ("another executable", Swap(game.PpuHash, new string('b', 40))),
            ("a real session", Swap("SyntheticFixture", "Field")),
            ("an unknown field", Swap("\"Format\":1", "\"Format\":1,\"More\":1")),
            ("a wrong width", Swap("\"Width\":4", "\"Width\":5")),
            ("a far offset", Swap("[32,-8,1]", "[32,-8,65537]")),
            ("too many offsets", Swap("[32,-8,1]", "[1,1,1,1,1,1,1]")),
            ("no offsets", Swap("[32,-8,1]", "[]")),
            ("missing offsets", Swap("[32,-8,1]", "null")),
            ("a boot that is not listed", Swap("\"Last\":1", "\"Last\":2")),
            ("a boot that confirms itself", Swap("\"First\":0,\"Last\":1", "\"First\":0,\"Last\":0")),
            ("one boot under two names", Swap(Boot(2), Boot(1))),
            ("the same chain twice", Swap("[32,-8,1]", "[32,-8,2]").Replace("\"Root\":4", "\"Root\":8", StringComparison.Ordinal)),
            ("too large", good + new string(' ', PointerChainStore.MaxBytes))
        ];
        foreach (var (name, text) in changed)
        {
            File.WriteAllText(path, text);
            Check(Load(out bad).Count == 0 && bad && !File.Exists(path) && File.Exists(path + ".damaged"),
                $"Pointer chains: a file with {name} must be set aside.");
        }

        File.WriteAllBytes(path, [0x7B, 0xC3, 0x28]);
        Check(Load(out bad).Count == 0 && bad, "Pointer chains: invalid UTF-8 must be set aside.");
        store.Save(book);
        Check(Text(Load(out bad)) == Text(book) && !bad, "Pointer chains: a save after damage recovers the file.");
        Check(Capture(() => new PointerChainBook(game with { Serial = "BLUS30002" }, Provenance).Merge(book)) is ArgumentException,
            "Pointer chains: chains of two games never meet.");

        // Full: the confirmed chain outlives any number of newer ones, new
        // ones still get in, and the largest file can be read back.
        var clock = System.Diagnostics.Stopwatch.StartNew();
        for (var round = 0; round < 12; round++)
        {
            book.Add(Boot(10 + round), Enumerable.Range(0, PointerDiscovery.MaxChains).Select(at => Chain(1000 + (round * PointerDiscovery.MaxChains) + at)));
        }

        var newest = PointerChainBook.KeyOf(Chain(999 + (12 * PointerDiscovery.MaxChains)));
        Check(book.Count == PointerChainBook.MaxChains && book.Chains.Any(item => item.Confirmed && item.Chain.RootOffset == 4) &&
              book.Chains.Any(item => PointerChainBook.KeyOf(item.Chain) == newest), "Pointer chains: a full book keeps confirmed and new chains.");
        var filled = clock.ElapsedMilliseconds;
        store.Save(book);
        var written = clock.ElapsedMilliseconds;
        Check(Text(Load(out bad)) == Text(book) && !bad, "Pointer chains: a full book loads back.");
        Console.WriteLine($"  full pointer chain file: {new FileInfo(path).Length / 1024} KiB, filled {filled} ms, saved {written - filled} ms, loaded {clock.ElapsedMilliseconds - written} ms");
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
