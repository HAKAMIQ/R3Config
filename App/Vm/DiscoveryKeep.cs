using System.IO;
using R3Config.Svc.Discovery;

namespace R3Config.Vm;

// What the user must be told about the saved pointer chains.
internal enum PointerChainNote
{
    None,
    Damaged,
    Unread,
    Unsaved
}

// The search of a boot that may still run. It names its game and boot, and the
// session it was read with, so it continues only there. Result is null when it
// was too large to keep.
internal sealed record DiscoverySearch(
    DiscoverySource Source,
    GuestLiveGame Game,
    DiscoveryResult? Result,
    Task Ended)
{
    public bool IsOf(GuestLiveGame game) => Game.Key == game.Key && Game.Boot == game.Boot;
}

internal sealed record DiscoveryResult(
    DiscoveryGoal Goal,
    ValueDiscovery Trace,
    GuestSweepStep Step,
    int Steps,
    bool SawDown,
    bool SawUp,
    uint? Selected);

// The game this program started for the write check, and its GDB port.
internal sealed record WatchBoot(int ProcessId, int Port, DateTime LaunchedUtc)
{
    // Windows gives the number of an ended process to a new one, which then
    // started later.
    public bool IsOf(GuestBootIdentity boot) =>
        boot.ProcessId == ProcessId && boot.ProcessStartedUtc <= LaunchedUtc.AddSeconds(1);
}

// What outlives a closed discovery window. The search lives in memory only and
// ends with its boot. Pointer chains go to the store, when there is one,
// because only a later boot can confirm them.
internal sealed class DiscoveryKeep(PointerChainStore? store = null)
{
    // The most a closed window may keep in memory.
    public long MaxSearchBytes { get; set; } = 32L * 1024 * 1024;

    private readonly Dictionary<(GuestGameKey Game, CheatProvenance Provenance), PointerChainBook> _books = [];
    private readonly HashSet<PointerChainBook> _unread = [];

    public DiscoverySearch? Search { get; private set; }

    public WatchBoot? Watch { get; set; }

    public void KeepSearch(DiscoverySearch search) =>
        Search = search.Result is { } result && result.Step.Result.Bytes > MaxSearchBytes ? search with { Result = null } : search;

    public void DropSearch() => Search = null;

    // The chains of this executable in this kind of session, never of another.
    public PointerChainBook Chains(GuestSweepStep step, out PointerChainNote note)
    {
        note = PointerChainNote.None;
        var key = (step.Game, step.Provenance);
        if (_books.TryGetValue(key, out var known) && !_unread.Contains(known))
        {
            return known;
        }

        PointerChainBook book;
        try
        {
            var damaged = false;
            book = store?.Load(step.Game, step.Provenance, out damaged) ?? new PointerChainBook(step.Game, step.Provenance);
            note = damaged ? PointerChainNote.Damaged : PointerChainNote.None;
            if (known is not null)
            {
                // Found while the file could not be read.
                book.Merge(known);
                _unread.Remove(known);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            note = PointerChainNote.Unread;
            book = known ?? new PointerChainBook(step.Game, step.Provenance);
            _unread.Add(book);
        }

        return _books[key] = book;
    }

    // A file that could not be read is not replaced: what it holds is unknown.
    public PointerChainNote Remember(GuestSweepStep step, PointerSearch found)
    {
        var book = Chains(step, out var note);
        var changed = book.Add(step.Session, found.Held.Concat(found.Chains));
        if (store is null || note == PointerChainNote.Unread || !(changed || book.Unsaved))
        {
            return note;
        }

        try
        {
            store.Save(book);
            book.Unsaved = false;
            return note;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            book.Unsaved = true;
            return PointerChainNote.Unsaved;
        }
    }
}
