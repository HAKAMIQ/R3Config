using R3Config.Mdl;

namespace R3Config.Svc;

// Offline reference model of Artemis Opcode B. Semantic authority: the pinned
// Artemis PS3 PRX (Dnawrkshp/ArtemisPS3 183ba3cb, ArtemisPS3-PRX/main.c) and
// the GUI that feeds it (ArtemisPS3-GUI/src/codes.c ShrinkCode, no case
// normalisation). Decode rejects every text whose PRX meaning is undefined;
// Run reproduces the scan loop of main.c:704-755 on a NclGuestImage.
public static class NclFindReplaceReference
{
    // main.c:65 scanInc; main.c:797 lineBuf[100] (memcpy without a bound,
    // NUL at index length, so a line of 100 or more bytes overflows).
    public const int ScanChunk = 0x1000;
    public const int LineBufferSize = 100;

    public static NclFindReplaceDecodeResult Decode(NclFindReplace op)
    {
        ArgumentNullException.ThrowIfNull(op);
        return Decode(op.Raw, op.SecondRaw);
    }

    public static NclFindReplaceDecodeResult Decode(string firstLine, string? secondLine) =>
        Decode(firstLine, secondLine, enforceLineBuffer: true);

    // enforceLineBuffer: false reads the intended textual meaning of a line the
    // PRX would copy past lineBuf[100]. That result is not PRX behaviour; the
    // caller must keep the legacy-runtime hazard (NclFindReplaceQualifier).
    public static NclFindReplaceDecodeResult Decode(string firstLine, string? secondLine, bool enforceLineBuffer)
    {
        ArgumentNullException.ThrowIfNull(firstLine);
        if (string.IsNullOrEmpty(secondLine))
        {
            return Fail(NclFindReplaceDefect.MissingSecondLine, "B needs a second line with original and replacement bytes.");
        }

        // isCodeLineValid (GUI and PRX): exactly two spaces, hex digits only.
        var first = firstLine.Split(' ');
        var second = secondLine.Split(' ');
        if (!IsHexLine(first) || !IsHexLine(second))
        {
            return Fail(NclFindReplaceDefect.LineShape, "Each B line must be three hex tokens separated by single spaces.");
        }

        if (first[0][0] != 'B')
        {
            // ParseLine switches on the raw character; only 'B' is find/replace.
            return Fail(NclFindReplaceDefect.LowercaseOpcode, "The PRX dispatches only an upper-case B.");
        }

        if (enforceLineBuffer && (firstLine.Length >= LineBufferSize || secondLine.Length >= LineBufferSize))
        {
            return Fail(NclFindReplaceDefect.LineBufferOverflow, $"A line of {LineBufferSize} or more characters overflows the PRX line buffer.");
        }

        var countText = first[0][1..];
        if (countText.Length > 8)
        {
            return Fail(NclFindReplaceDefect.CountTokenLength, "A count of more than 8 hex digits overflows the PRX address buffer.");
        }

        if (first[1].Length != 8 || first[2].Length != 8)
        {
            // Start is read as exactly 8 characters (main.c:529); the end is
            // read pairwise from its own length into 4 bytes (main.c:712).
            return Fail(NclFindReplaceDefect.AddressTokenLength, "Start and end must be exactly 8 hex digits.");
        }

        var originalText = second[1];
        var replacementText = second[2];
        if ((originalText.Length & 1) != 0 || (replacementText.Length & 1) != 0)
        {
            return Fail(NclFindReplaceDefect.OddPatternLength, "Byte patterns need an even number of hex digits.");
        }

        if (originalText.Length != replacementText.Length)
        {
            // main.c:562-563 sizes the original buffer by the replacement
            // length and the replacement buffer by the original length.
            return Fail(NclFindReplaceDefect.PatternLengthMismatch, "Original and replacement must have the same length.");
        }

        if (originalText.Length < 8)
        {
            // ReadHexPartial right-aligns into at least 4 bytes (main.c:222).
            return Fail(NclFindReplaceDefect.PatternTooShort, "Patterns shorter than 4 bytes are written outside their PRX buffer.");
        }

        if (originalText.Length / 2 >= ScanChunk)
        {
            return Fail(NclFindReplaceDefect.PatternTooLong, "A pattern of a whole scan chunk never advances the PRX scan.");
        }

        var start = PrxWord(first[1]);
        var stop = PrxWord(first[2]);
        var count = PrxCount(countText);
        var original = PrxBytes(originalText);
        var replacement = PrxBytes(replacementText);
        var definition = new NclFindReplaceDefinition(start, stop, count, original, replacement);

        var parsed = Convert.FromHexString(originalText).SequenceEqual(original) &&
            Convert.FromHexString(replacementText).SequenceEqual(replacement) &&
            Convert.ToUInt32(first[1], 16) == start &&
            Convert.ToUInt32(first[2], 16) == stop &&
            (countText.Length == 0 || ParsedCount(countText) == count);
        if (!parsed)
        {
            return new NclFindReplaceDecodeResult(
                NclFindReplaceDefect.CaseQuirkChangesBytes,
                definition,
                "Lower-case hex digits make the PRX use different bytes than the text states.");
        }

        return new NclFindReplaceDecodeResult(NclFindReplaceDefect.None, definition, string.Empty);
    }

    // main.c:704-755. The memory is changed in place by the writes.
    public static NclFindReplaceTrace Run(
        NclFindReplaceDefinition definition,
        NclGuestImage memory,
        NclChunkReadPolicy policy = NclChunkReadPolicy.Faithful) =>
        Run(definition, memory, policy, int.MaxValue, CancellationToken.None);

    // The same scan, bounded for callers that replay untrusted plans: it
    // observes cancellation cooperatively inside the CPU work, and once
    // maxMatches matches were modeled the next match ends the run with
    // BudgetExceeded before its write is modeled. Earlier modeled writes can
    // create matches an initial scan of the unmodified image never counted.
    public static NclFindReplaceTrace Run(
        NclFindReplaceDefinition definition,
        NclGuestImage memory,
        NclChunkReadPolicy policy,
        int maxMatches,
        CancellationToken cancel)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(memory);
        ArgumentOutOfRangeException.ThrowIfNegative(maxMatches);
        cancel.ThrowIfCancellationRequested();
        var original = definition.Original.ToArray();
        var replacement = definition.Replacement.ToArray();
        if (original.Length == 0 || original.Length >= ScanChunk || replacement.Length == 0)
        {
            throw new ArgumentException("The PRX scan is undefined for an empty pattern or one of a whole chunk.", nameof(definition));
        }

        ulong address = definition.Start;
        ulong end = definition.Stop;
        // temp is both the swap scratch and the match counter (main.c:722-747):
        // a reversed range starts the counter at the larger address.
        ulong temp = 0;
        if (end < address)
        {
            temp = address;
            address = end;
            end = temp;
        }

        var cmpSize = (ulong)original.Length;
        var binc = (ulong)replacement.Length;
        var step = ScanChunk - cmpSize;
        var chunk = new short[ScanChunk];
        var matches = new List<NclFindReplaceMatch>();
        var writes = new List<NclGuestWrite>();
        var chunksRead = 0;
        var chunksSkipped = 0;
        var work = 0;
        for (var current = address; current < end; current += step)
        {
            cancel.ThrowIfCancellationRequested();
            if (!memory.TryReadChunk(current, chunk, policy))
            {
                chunksSkipped++;
                continue;
            }

            chunksRead++;
            for (ulong offset = 0; offset < step; offset++)
            {
                if (definition.CountLimit > 0 && temp >= (ulong)definition.CountLimit)
                {
                    break;
                }

                if (current + offset >= end)
                {
                    break;
                }

                if (++work == 0x100)
                {
                    work = 0;
                    cancel.ThrowIfCancellationRequested();
                }

                // Compared against the chunk read before any write in it.
                if (!Equal(chunk, (int)offset, original))
                {
                    continue;
                }

                if (matches.Count >= maxMatches)
                {
                    return new NclFindReplaceTrace(matches, writes, chunksRead, chunksSkipped)
                    {
                        BudgetExceeded = true
                    };
                }

                var at = current + offset;
                // WriteMem skips address 0 (main.c:296) but the match counts.
                if (at != 0)
                {
                    var applied = memory.TryWrite(at, replacement);
                    writes.Add(new NclGuestWrite((uint)at, replacement, applied));
                }

                matches.Add(new NclFindReplaceMatch((uint)at, at != 0));
                offset += binc - 1;
                temp++;
            }
        }

        return new NclFindReplaceTrace(matches, writes, chunksRead, chunksSkipped);
    }

    private static bool Equal(short[] chunk, int offset, byte[] pattern)
    {
        for (var index = 0; index < pattern.Length; index++)
        {
            if (chunk[offset + index] != pattern[index])
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsHexLine(string[] tokens) =>
        tokens.Length == 3 &&
        tokens.All(token => token.Length > 0 && token.All(Uri.IsHexDigit));

    // main.c:220: c < 'A' ? c - '0' : c - '7', without case folding.
    private static int Nibble(char c) => c < 'A' ? c - '0' : c - '7';

    // ReadHex/ReadHexPartial for an even-length token: the high nibble is
    // truncated to 8 bits after the shift, the low nibble is OR-ed in whole.
    private static byte PrxByte(char high, char low) =>
        unchecked((byte)(((Nibble(high) << 4) & 0xFF) | (Nibble(low) & 0xFF)));

    private static byte[] PrxBytes(string text)
    {
        var bytes = new byte[text.Length / 2];
        for (var index = 0; index < bytes.Length; index++)
        {
            bytes[index] = PrxByte(text[index * 2], text[(index * 2) + 1]);
        }

        return bytes;
    }

    private static uint PrxWord(string text)
    {
        var bytes = PrxBytes(text);
        return ((uint)bytes[0] << 24) | ((uint)bytes[1] << 16) | ((uint)bytes[2] << 8) | bytes[3];
    }

    // ReadHexPartial into the zeroed 4-byte addrBuf, right-aligned (main.c:526),
    // then read as a signed int; a negative count becomes 0 (main.c:540-541).
    private static int PrxCount(string text)
    {
        var buffer = new byte[4];
        var digit = 0;
        for (var index = text.Length - 1; index >= 0; index--, digit++)
        {
            var value = Nibble(text[index]);
            var slot = 3 - (digit / 2);
            buffer[slot] = unchecked((byte)(buffer[slot] | ((digit & 1) == 0 ? value & 0xFF : (value << 4) & 0xFF)));
        }

        var count = unchecked((int)(((uint)buffer[0] << 24) | ((uint)buffer[1] << 16) | ((uint)buffer[2] << 8) | buffer[3]));
        return count < 0 ? 0 : count;
    }

    private static int ParsedCount(string text)
    {
        var value = unchecked((int)Convert.ToUInt32(text, 16));
        return value < 0 ? 0 : value;
    }

    private static NclFindReplaceDecodeResult Fail(NclFindReplaceDefect defect, string detail) =>
        new(defect, null, detail);
}
