using System.Globalization;
using R3Config.Mdl;

namespace R3Config.Svc;

// Diagnostic overlay for the ArtemisPs3 dialect: where the legacy Artemis
// GUI/PRX path (Dnawrkshp/ArtemisPS3 183ba3cb, ArtemisPS3-GUI/src/codes.c and
// ArtemisPS3-PRX/main.c) would run an opcode-0 line differently from the
// R3Config normalized reading. It never changes parsing, verification,
// lowering or eligibility; it only reports. Other opcodes are not
// characterized here (Opcode B has NclFindReplaceQualifier).
public static class NclArtemisLegacyCompat
{
    public const int PrxLineBufferSize = 100;

    // The text each physical line has when the GUI hands it to the PRX:
    // ReadNCL splits cheats at '#', line 0 is the name and line 1 the state;
    // ShrinkCode removes /* */ comments from the code lines (to the end of the
    // cheat when unterminated) and never trims. Newlines are kept so index i
    // is physical line i + 1 of the parser's normalized text.
    public static IReadOnlyList<string> GuiLines(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var lines = text
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n')
            .TrimStart('﻿')
            .Split('\n');
        var gui = (string[])lines.Clone();
        var segmentStart = 0;
        for (var index = 0; index <= lines.Length; index++)
        {
            if (index < lines.Length && !lines[index].Contains('#', StringComparison.Ordinal))
            {
                continue;
            }

            if (index < lines.Length)
            {
                gui[index] = lines[index][..lines[index].IndexOf('#', StringComparison.Ordinal)];
            }

            var codeFrom = segmentStart + 2;
            var last = Math.Min(index, lines.Length - 1);
            if (codeFrom <= last)
            {
                var parts = StripComments(string.Join('\n', gui[codeFrom..(last + 1)])).Split('\n');
                parts.CopyTo(gui, codeFrom);
            }

            segmentStart = index + 1;
        }

        return gui;
    }

    public static IReadOnlyList<NclArtemisLegacyFinding> Analyze(
        IReadOnlyList<string> guiLines,
        NclCheat cheat)
    {
        ArgumentNullException.ThrowIfNull(guiLines);
        ArgumentNullException.ThrowIfNull(cheat);
        var findings = new List<NclArtemisLegacyFinding>();
        if (cheat.Dialect != NclDialect.ArtemisPs3)
        {
            return findings;
        }

        foreach (var op in cheat.Operations.OfType<NclDirectWrite>())
        {
            var index = op.Line - 1;
            if (index < 0 || index >= guiLines.Count ||
                !string.Equals(guiLines[index].Trim(), op.Raw, StringComparison.Ordinal))
            {
                findings.Add(new NclArtemisLegacyFinding(NclArtemisLegacyKind.NotDetermined, op.Line, op.Raw, string.Empty));
                continue;
            }

            var gui = guiLines[index];
            if (!GuiAcceptsCodeLine(gui))
            {
                findings.Add(new NclArtemisLegacyFinding(NclArtemisLegacyKind.LineDropped, op.Line, op.Raw, gui));
                continue;
            }

            if (gui.Length >= PrxLineBufferSize)
            {
                findings.Add(new NclArtemisLegacyFinding(
                    NclArtemisLegacyKind.LineBufferOverflow,
                    op.Line,
                    gui.Length.ToString(CultureInfo.InvariantCulture),
                    PrxLineBufferSize.ToString(CultureInfo.InvariantCulture)));
            }

            var tokens = op.Raw.Split(' ');
            if (tokens.Length != 3)
            {
                continue;
            }

            var r3Address = op.Address.ToString("X8", CultureInfo.InvariantCulture);
            if (tokens[1].Length != 8)
            {
                findings.Add(new NclArtemisLegacyFinding(
                    NclArtemisLegacyKind.AddressTokenLength, op.Line, r3Address, PrxAddress(gui)));
            }
            else if (uint.TryParse(tokens[1], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var address) &&
                     address != ToUInt32(PrxBytes(tokens[1])))
            {
                findings.Add(new NclArtemisLegacyFinding(
                    NclArtemisLegacyKind.AddressDiffers, op.Line, r3Address, PrxAddress(gui)));
            }

            if ((tokens[2].Length & 1) == 0)
            {
                var prx = PrxBytes(tokens[2]);
                if (!prx.SequenceEqual(op.Value))
                {
                    findings.Add(new NclArtemisLegacyFinding(
                        NclArtemisLegacyKind.ValueDiffers,
                        op.Line,
                        Convert.ToHexString(op.Value.ToArray()),
                        Convert.ToHexString(prx)));
                }
            }
        }

        return findings;
    }

    // codes.c isCodeLineValid for a line that is neither text ("1 ") nor
    // float ("2 "): exactly two spaces and only hex digits, spaces, CR or LF,
    // case-insensitive, on the untrimmed line.
    public static bool GuiAcceptsCodeLine(string line)
    {
        ArgumentNullException.ThrowIfNull(line);
        if (line.Count(character => character == ' ') != 2)
        {
            return false;
        }

        foreach (var character in line)
        {
            var value = (int)character;
            if (value >= 0x61)
            {
                value -= 0x20;
            }

            var allowed = value is >= 0x30 and <= 0x39 or >= 0x41 and <= 0x46 or 0x20 or 0x0D or 0x0A;
            if (!allowed)
            {
                return false;
            }
        }

        return true;
    }

    // main.c ReadHex: (unsigned char)(nib(hi) << 4) | nib(lo), where nib is
    // c - '0' below 'A' and c - 0x37 otherwise; lower case is not handled.
    public static byte[] PrxBytes(string hex)
    {
        ArgumentNullException.ThrowIfNull(hex);
        var bytes = new byte[hex.Length / 2];
        for (var index = 0; index < bytes.Length; index++)
        {
            bytes[index] = (byte)(((Nibble(hex[2 * index]) << 4) & 0xFF) | Nibble(hex[(2 * index) + 1]));
        }

        return bytes;
    }

    private static int Nibble(char character) =>
        (character < 0x41 ? character - 0x30 : character - 0x37) & 0xFF;

    private static uint ToUInt32(byte[] bytes) =>
        ((uint)bytes[0] << 24) | ((uint)bytes[1] << 16) | ((uint)bytes[2] << 8) | bytes[3];

    // main.c:529 reads the address as exactly 8 characters after the first space.
    private static string PrxAddress(string line)
    {
        var space = line.IndexOf(' ', StringComparison.Ordinal);
        if (space < 0 || line.Length < space + 9)
        {
            return string.Empty;
        }

        return Convert.ToHexString(PrxBytes(line.Substring(space + 1, 8)));
    }

    private static string StripComments(string text)
    {
        var output = new System.Text.StringBuilder(text.Length);
        var inComment = false;
        for (var index = 0; index < text.Length; index++)
        {
            if (!inComment && index + 1 < text.Length && text[index] == '/' && text[index + 1] == '*')
            {
                inComment = true;
                index++;
                continue;
            }

            if (inComment && index + 1 < text.Length && text[index] == '*' && text[index + 1] == '/')
            {
                inComment = false;
                index++;
                continue;
            }

            if (!inComment || text[index] == '\n')
            {
                output.Append(text[index]);
            }
        }

        return output.ToString();
    }
}
