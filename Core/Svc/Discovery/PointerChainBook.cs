namespace R3Config.Svc.Discovery;

// A chain with the first and the last boot in which it led to a value the user
// had found. A boot is named by its session, so no boot confirms itself.
public sealed record KnownPointerChain(GuestPointerChain Chain, string First, string Last, int Boots)
{
    public bool Confirmed => Boots > 1;

    // The order in which chains were last seen, for choosing what to drop.
    internal long Seen { get; init; }
}

// The pointer chains of one executable, kept from boot to boot. Chains of
// another serial, version, executable or kind of session never get in: each
// has its own book.
public sealed class PointerChainBook
{
    public const int MaxChains = 4 * PointerDiscovery.MaxChains;

    private readonly Dictionary<string, KnownPointerChain> _chains = new(StringComparer.Ordinal);
    private long _seen;

    public PointerChainBook(GuestGameKey game, CheatProvenance provenance)
    {
        ArgumentNullException.ThrowIfNull(game);
        Game = game;
        Provenance = provenance;
    }

    public GuestGameKey Game { get; }

    public CheatProvenance Provenance { get; }

    public int Count => _chains.Count;

    // Set when the last save failed or chains were merged in, so that the next one is not skipped.
    public bool Unsaved { get; set; }

    // The chain seen last comes last.
    public IReadOnlyList<KnownPointerChain> Chains => [.. _chains.Values.OrderBy(item => item.Seen)];

    // What an earlier or later boot than this one also knows.
    public IReadOnlyList<GuestPointerChain> OfOtherBoots(string session) =>
        [.. Chains.Where(item => item.First != session || item.Last != session).Select(item => item.Chain)];

    // The chains that led to the searched value in this boot. True when this
    // added a chain or a boot.
    public bool Add(string session, IEnumerable<GuestPointerChain> chains)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(session);
        ArgumentNullException.ThrowIfNull(chains);
        var changed = false;
        foreach (var chain in chains)
        {
            changed |= Put(session, chain);
        }

        Trim();
        return changed;
    }

    // Chains that were found while the saved ones could not be read.
    public void Merge(PointerChainBook other)
    {
        ArgumentNullException.ThrowIfNull(other);
        if (other.Game != Game || other.Provenance != Provenance)
        {
            throw new ArgumentException("The chains belong to another game.", nameof(other));
        }

        foreach (var item in other.Chains)
        {
            Unsaved |= Put(item.First, item.Chain);
            Unsaved |= Put(item.Last, item.Chain);
        }

        Trim();
    }

    private bool Put(string session, GuestPointerChain chain)
    {
        var key = KeyOf(chain);
        if (!_chains.TryGetValue(key, out var known))
        {
            Put(key, new KnownPointerChain(chain, session, session, 1));
            return true;
        }

        var seen = known.First == session || known.Last == session;
        Put(key, seen ? known : known with { Last = session, Boots = known.Boots + 1 });
        return !seen;
    }

    // Chains seen last stay, but half of the places belong to confirmed ones:
    // one more search must not push out what two boots have proved.
    private void Trim()
    {
        if (_chains.Count <= MaxChains)
        {
            return;
        }

        var latest = _chains.OrderByDescending(item => item.Value.Seen).ToArray();
        var kept = latest.Where(item => item.Value.Confirmed).Take(MaxChains / 2).Select(item => item.Key).ToHashSet(StringComparer.Ordinal);
        foreach (var (key, _) in latest)
        {
            if (kept.Count < MaxChains)
            {
                kept.Add(key);
            }

            if (!kept.Contains(key))
            {
                _chains.Remove(key);
            }
        }
    }

    internal bool Restore(KnownPointerChain known)
    {
        var key = KeyOf(known.Chain);
        if (_chains.Count == MaxChains || _chains.ContainsKey(key))
        {
            return false;
        }

        Put(key, known);
        return true;
    }

    public static string KeyOf(GuestPointerChain chain)
    {
        ArgumentNullException.ThrowIfNull(chain);
        return $"{(int)chain.Width}:{chain.RootOffset:X}:{string.Join(',', chain.Offsets)}";
    }

    private void Put(string key, KnownPointerChain known) => _chains[key] = known with { Seen = ++_seen };
}
