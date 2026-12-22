using System.Buffers.Binary;
using System.Globalization;

namespace R3Config.Svc.Discovery;

// Numbers as a player reads them, to and from the big-endian bytes the scanner
// compares. Byte patterns have no number; they are written as hex.
public static class MemoryValueText
{
    public static bool TryParse(MemoryValueType type, string? text, out byte[] bytes)
    {
        bytes = [];
        var number = AsciiDigits((text ?? string.Empty).Trim());
        var signed = type is MemoryValueType.Signed8 or MemoryValueType.Signed16 or MemoryValueType.Signed32 or MemoryValueType.Signed64;
        var culture = CultureInfo.InvariantCulture;
        switch (type)
        {
            case MemoryValueType.SinglePrecision
                when float.TryParse(number, NumberStyles.Float, culture, out var value) && float.IsFinite(value):
                bytes = new byte[4];
                BinaryPrimitives.WriteSingleBigEndian(bytes, value);
                return true;
            case MemoryValueType.DoublePrecision
                when double.TryParse(number, NumberStyles.Float, culture, out var value) && double.IsFinite(value):
                bytes = new byte[8];
                BinaryPrimitives.WriteDoubleBigEndian(bytes, value);
                return true;
            case MemoryValueType.SinglePrecision or MemoryValueType.DoublePrecision or MemoryValueType.BytePattern:
                return false;
        }

        var width = new MemoryScanFormat(type).Width;
        var spare = 64 - (width * 8);
        ulong raw;
        if (signed)
        {
            if (!long.TryParse(number, NumberStyles.AllowLeadingSign, culture, out var value) || value << spare >> spare != value)
            {
                return false;
            }

            raw = unchecked((ulong)value);
        }
        else if (!ulong.TryParse(number, NumberStyles.None, culture, out raw) || raw << spare >> spare != raw)
        {
            return false;
        }

        var wide = new byte[8];
        BinaryPrimitives.WriteUInt64BigEndian(wide, raw);
        bytes = wide[(8 - width)..];
        return true;
    }

    // Null for a byte pattern.
    public static string? Format(MemoryValueType type, ReadOnlySpan<byte> bytes)
    {
        var culture = CultureInfo.InvariantCulture;
        return type switch
        {
            MemoryValueType.Unsigned8 => bytes[0].ToString(culture),
            MemoryValueType.Unsigned16 => BinaryPrimitives.ReadUInt16BigEndian(bytes).ToString(culture),
            MemoryValueType.Unsigned32 => BinaryPrimitives.ReadUInt32BigEndian(bytes).ToString(culture),
            MemoryValueType.Unsigned64 => BinaryPrimitives.ReadUInt64BigEndian(bytes).ToString(culture),
            MemoryValueType.Signed8 => unchecked((sbyte)bytes[0]).ToString(culture),
            MemoryValueType.Signed16 => BinaryPrimitives.ReadInt16BigEndian(bytes).ToString(culture),
            MemoryValueType.Signed32 => BinaryPrimitives.ReadInt32BigEndian(bytes).ToString(culture),
            MemoryValueType.Signed64 => BinaryPrimitives.ReadInt64BigEndian(bytes).ToString(culture),
            MemoryValueType.SinglePrecision => BinaryPrimitives.ReadSingleBigEndian(bytes).ToString(culture),
            MemoryValueType.DoublePrecision => BinaryPrimitives.ReadDoubleBigEndian(bytes).ToString(culture),
            _ => null
        };
    }

    // An Arabic keyboard can type Arabic-Indic digits and decimal separator.
    private static string AsciiDigits(string text) => string.Concat(text.Select(letter => letter switch
    {
        '\u066B' => '.',
        >= '\u0660' and <= '\u0669' => (char)('0' + (letter - '\u0660')),
        >= '\u06F0' and <= '\u06F9' => (char)('0' + (letter - '\u06F0')),
        _ => letter
    }));
}
