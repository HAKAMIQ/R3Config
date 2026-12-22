namespace R3Config.Svc.Discovery;

// The memory one batch was read into, kept for the next one. A sweep reads many
// batches of up to 16 MiB, and the runtime collects arrays of that size late:
// the program would hold the bytes of the whole game at once.
internal sealed class GuestBatchMemory
{
    private byte[]? _spare;

    // The bytes are not cleared: the caller fills all it asked for.
    public Lease Rent(int length)
    {
        var spare = Interlocked.Exchange(ref _spare, null);
        return new Lease(this, spare?.Length >= length ? spare : GC.AllocateUninitializedArray<byte>(length), length);
    }

    // Until it is disposed nobody else writes here. One that is never disposed
    // costs only the reuse.
    public sealed class Lease(GuestBatchMemory owner, byte[] bytes, int length) : IDisposable
    {
        private byte[]? _bytes = bytes;

        public Memory<byte> Memory => _bytes.AsMemory(0, length);

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _bytes, null) is { } done)
            {
                owner._spare = done;
            }
        }
    }
}
