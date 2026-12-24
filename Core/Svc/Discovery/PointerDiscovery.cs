using System.Collections.ObjectModel;
using System.Runtime.InteropServices;

namespace R3Config.Svc.Discovery;

public enum GuestPointerWidth
{
    Bits32 = 4,
    Bits64 = 8
}

public sealed class GuestPointerChain
{
    internal GuestPointerChain(GuestPointerWidth width, uint rootOffset, int[] offsets)
    {
        Width = width;
        RootOffset = rootOffset;
        Offsets = Array.AsReadOnly(offsets);
    }

    public GuestPointerWidth Width { get; }
    public uint RootOffset { get; }
    public ReadOnlyCollection<int> Offsets { get; }
}

// The distance from where a pointer points to the next address of its chain.
public readonly record struct PointerWindow(int Min, int Max);

// Pointers to one place near the target, from anywhere in the searched memory.
// They need no fixed root, so they say how the code may address the value, not
// how to find it again.
public readonly record struct PointerBase(int Offset, int References);

// Chains: shortest first. Held: the known chains that lead to the target now.
// Truncated: a limit ended the search, so more chains exist.
public sealed record PointerSearch(
    IReadOnlyList<GuestPointerChain> Chains,
    IReadOnlyList<GuestPointerChain> Held,
    IReadOnlyList<PointerBase> Bases,
    bool Truncated)
{
    public static PointerSearch Empty { get; } = new([], [], [], false);
}

public sealed record PointerBoot(
    string BuildIdentity,
    string Session,
    GuestMemoryRead Read,
    GuestScanRange Module,
    uint ExpectedAddress);

public static class PointerDiscovery
{
    public const int MaxDepth = 6;

    // Measured on 418 MiB of a real game: 1,024 ended inside the third level
    // for most objects, 4,096 costs at most 0.7 s and 32 MiB more.
    public const int MaxChains = 4096;
    public const int MaxSearchNodes = 1 << 20;
    public const int MaxWindow = 65_536;

    // Slots that point into one window, and chains that share one slot. Popular
    // objects have many pointers; without these limits one of them would use
    // up the search.
    private const int MaxFanIn = 4096;
    private const int MaxPerSlot = 8;
    private const int MaxBases = 64;

    // Reverse index of the supplied aligned pointer slots. Root module
    // addresses become offsets so each boot can provide a different base.
    public static PointerSearch Find(
        GuestMemoryRead read,
        IReadOnlyList<GuestScanRange> pointerRegions,
        GuestScanRange module,
        uint target,
        GuestPointerWidth width,
        PointerWindow window,
        int depth,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(read);
        Check(module, target, [window], depth);
        var format = Format(width);
        Span<byte> targetByte = stackalloc byte[1];
        if (!read(target, targetByte))
        {
            return PointerSearch.Empty;
        }

        var scan = MemoryScanner.First(read, pointerRegions, format,
            new MemoryScanFilter(MemoryScanKind.GreaterThan, new byte[format.Width]),
            format.Width, cancellationToken);
        return Find(scan, module, target, width, [window], depth, [], cancellationToken);
    }

    // The same search over slots that were already collected, for example by a
    // sweep that kept only the words that can point into the scanned memory.
    // The windows are tried in order until one gives a chain. known: chains of
    // earlier boots, resolved in these slots instead of being found again, so
    // a search that stopped at a limit can still confirm them.
    public static PointerSearch Find(
        MemoryScanResult slots,
        GuestScanRange module,
        uint target,
        GuestPointerWidth width,
        IReadOnlyList<PointerWindow> windows,
        int depth,
        IReadOnlyList<GuestPointerChain> known,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(slots);
        ArgumentNullException.ThrowIfNull(known);
        Check(module, target, windows, depth);
        if (slots.Format != Format(width))
        {
            throw new ArgumentException("The slots hold values of another pointer width.", nameof(slots));
        }

        var index = new PointerSlotIndex(slots, width, cancellationToken);
        var chains = new List<GuestPointerChain>();
        var truncated = false;
        foreach (var window in windows)
        {
            truncated = Search(index, module, target, width, window, depth, chains, cancellationToken);
            if (chains.Count > 0)
            {
                break;
            }
        }

        return new PointerSearch(
            chains.AsReadOnly(),
            [.. known.Where(chain => chain.Width == width && Leads(slots, module, chain, target))],
            Bases(index, target, windows[^1]),
            truncated);
    }

    // Breadth first from the target back to the module, so every chain of one
    // length comes before the longer ones, and the nearest objects first. A
    // slot of the module is a root: what points to it adds nothing. True when
    // a limit was reached.
    private static bool Search(
        PointerSlotIndex slots, GuestScanRange module, uint target, GuestPointerWidth width, PointerWindow window, int depth,
        List<GuestPointerChain> chains, CancellationToken cancellationToken)
    {
        var nodes = new List<Node>();
        var uses = new Dictionary<uint, int>();
        var truncated = false;
        var from = -1;
        var to = 0;
        for (var level = 0; level < depth && from < to; level++)
        {
            for (var parent = from; parent < to; parent++)
            {
                var destination = parent < 0 ? target : nodes[parent].Slot;
                if (parent < 0 || !Within(module, destination, (int)width))
                {
                    slots.Want(Lowest(destination, window), Highest(destination, window));
                }
            }

            var index = slots.Take();
            for (var parent = from; parent < to; parent++)
            {
                if ((parent & 0xFF) == 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                }

                var destination = parent < 0 ? target : nodes[parent].Slot;
                if (parent >= 0 && Within(module, destination, (int)width))
                {
                    continue;
                }

                var taken = 0;
                var lowest = Lowest(destination, window);
                var highest = Highest(destination, window);

                // Downwards: the pointer closest to the destination first. An
                // object that holds a pointer is itself word aligned.
                var end = highest < lowest ? 0 : LowerBound(index, (ulong)(highest + 1) << 32);
                while (end > 0 && taken < MaxFanIn && (long)(index[end - 1] >> 32) >= lowest)
                {
                    var pointer = index[end - 1] >> 32;
                    var start = LowerBound(index, pointer << 32);
                    for (var at = level > 0 && pointer % sizeof(uint) != 0 ? end : start; at < end && taken < MaxFanIn; at++)
                    {
                        var slot = unchecked((uint)index[at]);
                        if (slot == target || OnPath(nodes, parent, slot))
                        {
                            continue;
                        }

                        ref var used = ref CollectionsMarshal.GetValueRefOrAddDefault(uses, slot, out _);
                        if (used == MaxPerSlot)
                        {
                            truncated = true;
                            continue;
                        }

                        if (nodes.Count == MaxSearchNodes)
                        {
                            return true;
                        }

                        taken++;
                        used++;
                        nodes.Add(new Node(slot, parent, (int)(destination - (long)pointer)));
                        if (Within(module, slot, (int)width))
                        {
                            if (chains.Count == MaxChains)
                            {
                                return true;
                            }

                            chains.Add(new GuestPointerChain(width, slot - module.Start, Offsets(nodes)));
                        }
                    }

                    end = start;
                }

                truncated |= taken == MaxFanIn;
            }

            from = Math.Max(0, to);
            to = nodes.Count;
        }

        return truncated;
    }

    private readonly record struct Node(uint Slot, int Parent, int Offset);

    private static long Lowest(uint destination, PointerWindow window) => Math.Max(1, (long)destination - window.Max);

    private static long Highest(uint destination, PointerWindow window) => Math.Min(uint.MaxValue, (long)destination - window.Min);

    private static bool OnPath(List<Node> nodes, int at, uint slot)
    {
        for (; at >= 0; at = nodes[at].Parent)
        {
            if (nodes[at].Slot == slot)
            {
                return true;
            }
        }

        return false;
    }

    // From the last node, the root, to the target.
    private static int[] Offsets(List<Node> nodes)
    {
        var offsets = new List<int>(MaxDepth);
        for (var at = nodes.Count - 1; at >= 0; at = nodes[at].Parent)
        {
            offsets.Add(nodes[at].Offset);
        }

        return [.. offsets];
    }

    // The most referenced places first: a real object has more pointers to its
    // start than an arbitrary address inside another one.
    private static PointerBase[] Bases(PointerSlotIndex slots, uint target, PointerWindow window)
    {
        var found = new List<PointerBase>();
        slots.Want(Lowest(target, window), Highest(target, window));
        var index = slots.Take();
        var at = LowerBound(index, (ulong)Math.Max(1, (long)target - window.Max) << 32);
        while (at < index.Length && (long)(index[at] >> 32) <= (long)target - window.Min)
        {
            var pointer = index[at] >> 32;
            var next = LowerBound(index, (pointer + 1) << 32);
            found.Add(new PointerBase((int)(target - (long)pointer), next - at));
            at = next;
        }

        return [.. found.OrderByDescending(item => item.References).ThenBy(item => Math.Abs((long)item.Offset)).Take(MaxBases)];
    }

    private static bool Leads(MemoryScanResult slots, GuestScanRange module, GuestPointerChain chain, uint target)
    {
        var root = (ulong)module.Start + chain.RootOffset;
        if (root > uint.MaxValue || !Within(module, (uint)root, (int)chain.Width))
        {
            return false;
        }

        var cursor = (uint)root;
        foreach (var offset in chain.Offsets)
        {
            if (SlotAt(slots, cursor) is not (>= 0 and var at))
            {
                return false;
            }

            var next = (long)PointerSlotIndex.ReadPointer(slots.ValueAt(at), chain.Width) + offset;
            if (next is <= 0 or > uint.MaxValue)
            {
                return false;
            }

            cursor = (uint)next;
        }

        return cursor == target;
    }

    // Results keep their addresses in ascending order.
    private static int SlotAt(MemoryScanResult slots, uint address)
    {
        var low = 0;
        var high = slots.Count - 1;
        while (low <= high)
        {
            var middle = low + ((high - low) / 2);
            var found = slots.AddressAt(middle);
            if (found == address)
            {
                return middle;
            }

            if (found < address)
            {
                low = middle + 1;
            }
            else
            {
                high = middle - 1;
            }
        }

        return -1;
    }

    private static void Check(GuestScanRange module, uint target, IReadOnlyList<PointerWindow> windows, int depth)
    {
        ArgumentNullException.ThrowIfNull(windows);
        ArgumentOutOfRangeException.ThrowIfLessThan(depth, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(depth, MaxDepth);
        if (!ValidModule(module) || target == 0 || windows.Count == 0 ||
            windows.Any(window => window.Min > window.Max || window.Min < -MaxWindow || window.Max > MaxWindow))
        {
            throw new ArgumentException("A valid target, root module and bounded signed offsets are required.");
        }
    }

    internal static MemoryScanFormat Format(GuestPointerWidth width) => width switch
    {
        GuestPointerWidth.Bits32 => new MemoryScanFormat(MemoryValueType.Unsigned32),
        GuestPointerWidth.Bits64 => new MemoryScanFormat(MemoryValueType.Unsigned64),
        _ => throw new ArgumentOutOfRangeException(nameof(width))
    };

    private static int LowerBound(ulong[] index, ulong value)
    {
        var found = Array.BinarySearch(index, value);
        return found >= 0 ? found : ~found;
    }

    public static bool TryResolve(GuestMemoryRead read, GuestScanRange module, GuestPointerChain chain, out uint address)
    {
        ArgumentNullException.ThrowIfNull(read);
        ArgumentNullException.ThrowIfNull(chain);
        address = 0;
        var root = (ulong)module.Start + chain.RootOffset;
        var width = (int)chain.Width;
        if (!ValidModule(module) || root > uint.MaxValue || !Within(module, (uint)root, width))
        {
            return false;
        }

        var cursor = (uint)root;
        Span<byte> bytes = stackalloc byte[width];
        Span<uint> visited = stackalloc uint[MaxDepth];
        var level = 0;
        foreach (var offset in chain.Offsets)
        {
            if (cursor % (uint)width != 0 || visited[..level].Contains(cursor) || !read(cursor, bytes))
            {
                return false;
            }

            visited[level++] = cursor;
            var pointer = PointerSlotIndex.ReadPointer(bytes, chain.Width);
            if (pointer is 0 or > uint.MaxValue)
            {
                return false;
            }

            var next = (long)pointer + offset;
            if (next is <= 0 or > uint.MaxValue)
            {
                return false;
            }

            cursor = (uint)next;
        }

        if (visited[..level].Contains(cursor) || !read(cursor, bytes[..1]))
        {
            return false;
        }

        address = cursor;
        return true;
    }

    public static bool ConfirmsAcrossBoots(GuestPointerChain chain, PointerBoot first, PointerBoot second)
    {
        ArgumentNullException.ThrowIfNull(first);
        ArgumentNullException.ThrowIfNull(second);
        return !string.IsNullOrWhiteSpace(first.BuildIdentity) &&
               !string.IsNullOrWhiteSpace(first.Session) &&
               !string.IsNullOrWhiteSpace(second.Session) &&
               string.Equals(first.BuildIdentity, second.BuildIdentity, StringComparison.Ordinal) &&
               !string.Equals(first.Session, second.Session, StringComparison.Ordinal) &&
               TryResolve(first.Read, first.Module, chain, out var firstAddress) &&
               firstAddress == first.ExpectedAddress &&
               TryResolve(second.Read, second.Module, chain, out var secondAddress) &&
               secondAddress == second.ExpectedAddress;
    }

    private static bool ValidModule(GuestScanRange module) =>
        module.Length > 0 && module.End <= (1UL << 32);

    private static bool Within(GuestScanRange module, uint address, int width) =>
        address >= module.Start && (ulong)address + (uint)width <= module.End;
}
