using System.Buffers.Binary;
using System.Text;

namespace R3Config.PineHelper;

// The complete PINE command allowlist (RPCS3 0ca5eb0e 3rdparty/pine/pine_server.h).
// Closed: writes (0x04-0x07), save/load state (0x09-0x0A) and every other value
// have no member, and the builder rejects any value that is not a member.
public enum PineCommand : byte
{
    Read8 = 0x00,
    Read16 = 0x01,
    Read32 = 0x02,
    Read64 = 0x03,
    Version = 0x08,
    Title = 0x0B,
    Id = 0x0C,
    Uuid = 0x0D,
    GameVersion = 0x0E,
    Status = 0x0F
}

public enum PineEmuStatus : uint
{
    Running = 0,
    Paused = 1,
    Shutdown = 2
}

public readonly record struct PineRequest(PineCommand Command, uint Address = 0)
{
    public bool IsRead => Command is PineCommand.Read8 or PineCommand.Read16 or PineCommand.Read32 or PineCommand.Read64;

    public bool IsString => Command is PineCommand.Version or PineCommand.Title or PineCommand.Id or
        PineCommand.Uuid or PineCommand.GameVersion;

    public int ReadWidth => Command switch
    {
        PineCommand.Read8 => 1,
        PineCommand.Read16 => 2,
        PineCommand.Read32 => 4,
        PineCommand.Read64 => 8,
        _ => 0
    };
}

// One decoded reply value: Number for reads and Status (as sent: native LE),
// Text for string commands.
public readonly record struct PineValue(PineCommand Command, ulong Number, string? Text);

public sealed class PineProtocolException(string message, bool batchFailed = false) : Exception(message)
{
    // The server answered IPC_FAIL: one command of the batch failed.
    public bool BatchFailed { get; } = batchFailed;
}

public static class PineProtocol
{
    // pine_server.h: MAX_IPC_SIZE 650000 (request), MAX_IPC_RETURN_SIZE 450000 (reply).
    public const int MaxRequestBytes = 650_000;
    public const int MaxReplyBytes = 450_000;
    public const int MaxStringBytes = 256;
    public const byte ResultOk = 0x00;
    public const byte ResultFail = 0xFF;

    // [u32 LE total size including itself][cmd][u32 LE address for reads]...
    public static byte[] BuildRequest(IReadOnlyList<PineRequest> requests)
    {
        ArgumentNullException.ThrowIfNull(requests);
        if (requests.Count == 0)
        {
            throw new PineProtocolException("A PINE batch needs at least one command.");
        }

        var size = 4L;
        foreach (var request in requests)
        {
            if (!Enum.IsDefined(request.Command))
            {
                throw new PineProtocolException($"PINE command 0x{(byte)request.Command:X2} is not on the read-only allowlist.");
            }

            // The server advances 4 argument bytes for Status although it has none,
            // so Status is only safe as the whole batch.
            if (request.Command == PineCommand.Status && requests.Count != 1)
            {
                throw new PineProtocolException("PINE Status must be sent alone.");
            }

            size += request.IsRead ? 5 : 1;
        }

        if (size > MaxRequestBytes)
        {
            throw new PineProtocolException($"PINE request of {size} bytes exceeds {MaxRequestBytes}.");
        }

        var buffer = new byte[size];
        BinaryPrimitives.WriteUInt32LittleEndian(buffer, (uint)size);
        var offset = 4;
        foreach (var request in requests)
        {
            buffer[offset++] = (byte)request.Command;
            if (request.IsRead)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(offset), request.Address);
                offset += 4;
            }
        }

        return buffer;
    }

    // Exact reply size when every command has a fixed width; null with strings.
    public static int? FixedReplySize(IReadOnlyList<PineRequest> requests)
    {
        ArgumentNullException.ThrowIfNull(requests);
        if (requests.Any(request => request.IsString))
        {
            return null;
        }

        return 5 + requests.Sum(request => request.Command == PineCommand.Status ? 4 : request.ReadWidth);
    }

    // Upper bound used before any allocation: strings are at most 4 + 256 bytes.
    public static int MaxReplySize(IReadOnlyList<PineRequest> requests)
    {
        ArgumentNullException.ThrowIfNull(requests);
        return Math.Min(
            MaxReplyBytes,
            FixedReplySize(requests) ?? 5 + requests.Sum(request =>
                request.IsString ? 4 + MaxStringBytes : request.Command == PineCommand.Status ? 4 : request.ReadWidth));
    }

    // Validates a declared reply size before the body is read.
    public static void CheckDeclaredSize(uint declared, IReadOnlyList<PineRequest> requests)
    {
        ArgumentNullException.ThrowIfNull(requests);
        if (declared == 5)
        {
            return; // a FAIL reply, or an empty OK that Parse rejects
        }

        var exact = FixedReplySize(requests);
        if (declared < 5 || declared > MaxReplySize(requests) || (exact is { } size && declared != size))
        {
            throw new PineProtocolException($"PINE reply declares {declared} bytes; the batch allows {exact?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "at most " + MaxReplySize(requests).ToString(System.Globalization.CultureInfo.InvariantCulture)}.");
        }
    }

    // reply: [u32 LE size][u8 result][values]; every byte must be accounted for.
    public static IReadOnlyList<PineValue> ParseReply(ReadOnlySpan<byte> reply, IReadOnlyList<PineRequest> requests)
    {
        ArgumentNullException.ThrowIfNull(requests);
        if (reply.Length < 5)
        {
            throw new PineProtocolException("PINE reply is shorter than its header.");
        }

        var declared = BinaryPrimitives.ReadUInt32LittleEndian(reply);
        if (declared != (uint)reply.Length)
        {
            throw new PineProtocolException($"PINE reply declares {declared} bytes but has {reply.Length}.");
        }

        if (reply[4] == ResultFail)
        {
            throw new PineProtocolException("PINE reported a failed batch; no value of it is used.", batchFailed: true);
        }

        if (reply[4] != ResultOk)
        {
            throw new PineProtocolException($"PINE reply has unknown result code 0x{reply[4]:X2}.");
        }

        CheckDeclaredSize(declared, requests);
        var values = new List<PineValue>(requests.Count);
        var offset = 5;
        foreach (var request in requests)
        {
            if (request.IsString)
            {
                values.Add(new PineValue(request.Command, 0, ReadString(reply, ref offset, request.Command)));
                continue;
            }

            var width = request.Command == PineCommand.Status ? 4 : request.ReadWidth;
            Need(reply, offset, width);
            var slice = reply.Slice(offset, width);
            ulong number = width switch
            {
                1 => slice[0],
                2 => BinaryPrimitives.ReadUInt16LittleEndian(slice),
                4 => BinaryPrimitives.ReadUInt32LittleEndian(slice),
                _ => BinaryPrimitives.ReadUInt64LittleEndian(slice)
            };
            offset += width;
            if (request.Command == PineCommand.Status && !Enum.IsDefined((PineEmuStatus)number))
            {
                throw new PineProtocolException($"PINE Status {number} is not a known state.");
            }

            values.Add(new PineValue(request.Command, number, null));
        }

        if (offset != reply.Length)
        {
            throw new PineProtocolException($"PINE reply has {reply.Length - offset} unexpected trailing bytes.");
        }

        return values;
    }

    // Read64 arrives as the host (little-endian) image of the guest big-endian
    // value; the guest bytes are its big-endian encoding.
    public static void WriteGuestBytes(ulong value, Span<byte> destination) =>
        BinaryPrimitives.WriteUInt64BigEndian(destination, value);

    private static string ReadString(ReadOnlySpan<byte> reply, ref int offset, PineCommand command)
    {
        Need(reply, offset, 4);
        var length = BinaryPrimitives.ReadUInt32LittleEndian(reply[offset..]);
        offset += 4;
        if (length is 0 or > MaxStringBytes)
        {
            throw new PineProtocolException($"PINE {command} string length {length} is outside 1..{MaxStringBytes}.");
        }

        Need(reply, offset, (int)length);
        var bytes = reply.Slice(offset, (int)length);
        offset += (int)length;
        if (bytes[^1] != 0 || bytes[..^1].Contains((byte)0))
        {
            throw new PineProtocolException($"PINE {command} string is not one NUL-terminated value.");
        }

        var body = bytes[..^1];
        if (command is PineCommand.Id or PineCommand.Uuid or PineCommand.GameVersion &&
            body.ToArray().Any(value => value is < 0x20 or > 0x7E))
        {
            throw new PineProtocolException($"PINE {command} must be printable ASCII.");
        }

        try
        {
            return new UTF8Encoding(false, true).GetString(body);
        }
        catch (DecoderFallbackException)
        {
            throw new PineProtocolException($"PINE {command} is not valid UTF-8.");
        }
    }

    private static void Need(ReadOnlySpan<byte> reply, int offset, int count)
    {
        if (count < 0 || offset > reply.Length - count)
        {
            throw new PineProtocolException("PINE reply ends inside a value.");
        }
    }
}
