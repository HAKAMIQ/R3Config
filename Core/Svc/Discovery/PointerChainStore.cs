using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace R3Config.Svc.Discovery;

// Keeps one PointerChainBook per executable in its own small file, so that a
// later boot can confirm a chain after R3Config was closed. It holds offsets
// and hashes of sessions, never memory. A damaged file is set aside and starts
// over; a file that only cannot be read now is an error and is not replaced.
// R3Config runs once per user, so nothing else writes here.
public sealed class PointerChainStore(string folder)
{
    public const int MaxBytes = 8 * 1024 * 1024;
    private const int Format = 1;
    private const int SessionLength = 64;

    private static readonly JsonSerializerOptions Options = new()
    {
        MaxDepth = 8,
        UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow
    };

    public string PathOf(GuestGameKey game, CheatProvenance provenance)
    {
        ArgumentNullException.ThrowIfNull(game);
        return Path.Combine(
            folder, GuestSnapshotRules.Hash(provenance.ToString(), game.Serial, game.AppVersion, game.PpuHash)[..32] + ".json");
    }

    // damaged: the file could not be understood and was set aside.
    public PointerChainBook Load(GuestGameKey game, CheatProvenance provenance, out bool damaged)
    {
        var path = PathOf(game, provenance);
        damaged = false;
        if (!File.Exists(path))
        {
            return new PointerChainBook(game, provenance);
        }

        try
        {
            return Read(R3Bound.ReadUtf8(path, MaxBytes, "R3Config pointer chains"), game, provenance);
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException or DecoderFallbackException)
        {
            Trace.TraceWarning($"R3Config pointer chains are damaged: {ex.Message}");
            damaged = true;
            File.Move(path, path + ".damaged", overwrite: true);
            return new PointerChainBook(game, provenance);
        }
    }

    public void Save(PointerChainBook book)
    {
        ArgumentNullException.ThrowIfNull(book);
        var chains = book.Chains;
        var sessions = chains.SelectMany(item => new[] { item.First, item.Last }).Distinct(StringComparer.Ordinal).ToArray();
        var index = sessions.Select((session, at) => (session, at)).ToDictionary(item => item.session, item => item.at, StringComparer.Ordinal);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(
            new Saved(
                Format, book.Provenance.ToString(), book.Game.Serial, book.Game.AppVersion, book.Game.PpuHash, sessions,
                [.. chains.Select(item => new SavedChain(
                    (int)item.Chain.Width, item.Chain.RootOffset, [.. item.Chain.Offsets], index[item.First], index[item.Last], item.Boots))]),
            Options);
        Directory.CreateDirectory(folder);
        AtomicFile.Write(PathOf(book.Game, book.Provenance), bytes, AtomicCommit.Move);
    }

    // Everything is checked: a changed file must not point the search at
    // another game or make a boot confirm itself.
    private static PointerChainBook Read(string text, GuestGameKey game, CheatProvenance provenance)
    {
        var saved = JsonSerializer.Deserialize<Saved>(text, Options);
        if (saved is not { Format: Format, Sessions: { } sessions, Chains: { } chains } ||
            saved.Provenance != provenance.ToString() || new GuestGameKey(saved.Serial, saved.Version, saved.Ppu) != game ||
            sessions.Any(session => session is not { Length: SessionLength } || !session.All(char.IsAsciiHexDigitUpper)) ||
            sessions.Distinct(StringComparer.Ordinal).Count() != sessions.Length)
        {
            throw new InvalidDataException("The file belongs to another game or format.");
        }

        var book = new PointerChainBook(game, provenance);
        foreach (var item in chains)
        {
            if (item is not { Offsets: { Length: > 0 and <= PointerDiscovery.MaxDepth } offsets } ||
                !Enum.IsDefined((GuestPointerWidth)item.Width) ||
                offsets.Any(offset => offset is < -PointerDiscovery.MaxWindow or > PointerDiscovery.MaxWindow) ||
                item.First < 0 || item.First >= sessions.Length || item.Last < 0 || item.Last >= sessions.Length ||
                item.Boots < 1 || (item.Boots == 1) != (item.First == item.Last) ||
                !book.Restore(new KnownPointerChain(
                    new GuestPointerChain((GuestPointerWidth)item.Width, item.Root, offsets), sessions[item.First], sessions[item.Last], item.Boots)))
            {
                throw new InvalidDataException("A pointer chain in the file is not valid.");
            }
        }

        return book;
    }

    private sealed record Saved(
        int Format, string Provenance, string Serial, string Version, string Ppu, string[] Sessions, SavedChain[] Chains);

    private sealed record SavedChain(int Width, uint Root, int[] Offsets, int First, int Last, int Boots);
}
