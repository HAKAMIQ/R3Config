namespace R3Config.Svc.Discovery;

public static class PpuControlFlow
{
    public const int MaxInstructions = 16_384;

    // Static traversal follows resolved direct branches and fall-throughs
    // within the supplied code range. Indirect targets remain unresolved.
    public static IReadOnlyList<PpuInstruction> Trace(
        GuestMemoryRead read,
        GuestScanRange code,
        uint entry,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(read);
        if (code.Start % 4 != 0 || code.Length % 4 != 0 || code.Length == 0 ||
            code.End > (1UL << 32) || entry % 4 != 0 || entry < code.Start || (ulong)entry + 4 > code.End)
        {
            throw new ArgumentException("An aligned entry in a bounded, word-aligned code range is required.");
        }

        var instructions = new List<PpuInstruction>();
        var visited = new HashSet<uint> { entry };
        var pending = new Queue<uint>();
        pending.Enqueue(entry);
        Span<byte> bytes = stackalloc byte[4];
        while (pending.TryDequeue(out var address))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!read(address, bytes))
            {
                continue;
            }

            var instruction = PpuDecoder.Decode(address, bytes);
            var next = instruction.Successors();
            instructions.Add(instruction);
            Enqueue(next.BranchTarget);
            Enqueue(next.FallThrough);
        }

        return instructions.AsReadOnly();

        void Enqueue(uint? target)
        {
            if (target is { } next && next >= code.Start && (ulong)next + 4 <= code.End && visited.Add(next))
            {
                if (visited.Count > MaxInstructions)
                {
                    throw new MemoryScanLimitException("Static control flow exceeded its instruction limit.");
                }

                pending.Enqueue(next);
            }
        }
    }
}
