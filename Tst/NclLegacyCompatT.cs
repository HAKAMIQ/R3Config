using System.IO;
using System.IO.Compression;
using R3Config.Mdl;
using R3Config.Svc;

namespace R3Config.Tests;

// D8: operations keep their physical source line when blank lines sit inside
// a cheat body (modern '#' and legacy brace Artemis, LF and CRLF).
// D7: NclArtemisLegacyCompat reports, per converted opcode-0 line, where the
// legacy Artemis GUI/PRX (183ba3cb) runs it differently; the conversion
// itself is unchanged. The corpus pins are the turn-3 D7 measurement.
internal static class NclLegacyCompatT
{
    private static readonly string LongLine = "0 00100060 " + new string('A', 90);

    private static readonly string[] Modern =
    [
        "Infinite HP",                    // 1
        "0",                              // 2
        "0 00100000 11223344",            // 3
        "",                               // 4
        "0 00100010 55667788 /* note */", // 5  GUI keeps a trailing space -> dropped
        "   ",                            // 6
        "/* block",                       // 7
        "   comment */",                  // 8
        "0 00100020 3CC04b18",            // 9  PRX reads 4b as 6B
        "#",                              // 10
        "Second",                         // 11
        "0",                              // 12
        "",                               // 13
        "0 0010004c 00000001",            // 14 PRX reads the address as 0010006C
        "0 00100030 01020304 ",           // 15 trailing space -> dropped
        "0 0100050 01",                   // 16 7-digit address
        "#",                              // 17
        "Long",                           // 18
        "0",                              // 19
        LongLine                          // 20 101 characters
    ];

    public static void Run()
    {
        PhysicalLines();
        LegacyBraceLines();
        SourceAssociation();
        Primitives();
        Findings();
        Corpus();
        Console.WriteLine("NCL legacy compatibility PASS (D8 physical lines, D7 findings, corpus pins).");
    }

    private static void PhysicalLines()
    {
        foreach (var newline in new[] { "\n", "\r\n" })
        {
            var document = NclParser.ReadText(string.Join(newline, Modern), "synthetic.ncl", NclDialect.ArtemisPs3);
            var lines = document.Cheats.Select(cheat => cheat.Operations.Select(op => op.Line).ToArray()).ToArray();
            Assert(document.Cheats.Count == 3, "Three '#' segments must give three cheats.");
            Assert(lines[0].SequenceEqual([3, 5, 9]) && lines[1].SequenceEqual([14, 15, 16]) && lines[2].SequenceEqual([20]),
                $"Operations must carry physical lines ({newline.Length}-char newline): " +
                string.Join(" | ", lines.Select(item => string.Join(",", item))));
            var low = NclStaticLowerer.Lower(document.Cheats[0]);
            Assert(low.IsOk && low.Writes.Select(write => write.SourceLine).SequenceEqual([3, 5, 9]),
                "Lowered writes must report the same physical lines.");
            Assert(Convert.ToHexString(low.Writes[2].Bytes.ToArray()) == "3CC04B18" && low.Writes[2].Address == 0x00100020,
                "The normalized reading of a lower-case value must not change.");
        }
    }

    private static void LegacyBraceLines()
    {
        var text = string.Join("\r\n", "{", "0", "Legacy", "0 00200000 01020304", "", "0 00200004 05060708", "}");
        var cheat = NclParser.ReadText(text, "legacy.ncl", NclDialect.ArtemisPs3).Cheats.Single();
        Assert(cheat.Operations.Select(op => op.Line).SequenceEqual([4, 6]),
            "Legacy brace Artemis bodies must keep physical lines after a blank line.");
    }

    // The B source check compares the physical lines the PRX would read; with
    // drifting line numbers it reported a false divergence (Mass Effect 2).
    private static void SourceAssociation()
    {
        var text = string.Join("\n", "Find", "0", "0 00300000 01020304", "", "B 00010000 00020000", "B 11223344 55667788", "#");
        var document = NclParser.ReadText(text, "find.ncl", NclDialect.ArtemisPs3);
        var cheat = document.Cheats.Single();
        var op = cheat.Operations.OfType<NclFindReplace>().Single();
        Assert(op.Line == 5, $"B must sit on physical line 5, not {op.Line}.");
        var status = NclSemanticVerifier.Verify(document).Items.Single().Status;
        var result = NclFindReplaceQualifier.Qualify(cheat, status, text.Split('\n'));
        Assert(!result.Reasons.Contains(NclFindReplaceReason.SourceTextDivergence),
            "A B pair after a blank line must match its own physical source lines.");
    }

    private static void Primitives()
    {
        Assert(Convert.ToHexString(NclArtemisLegacyCompat.PrxBytes("3CC04b18")) == "3CC06B18", "PRX ReadHex: 4b -> 6B.");
        Assert(Convert.ToHexString(NclArtemisLegacyCompat.PrxBytes("aAbB")) == "AABB", "Lower case under A-F high digits is harmless.");
        Assert(Convert.ToHexString(NclArtemisLegacyCompat.PrxBytes("0c")) == "2C", "PRX ReadHex: 0c -> 2C.");
        Assert(NclArtemisLegacyCompat.GuiAcceptsCodeLine("0 00100000 aabbccdd"), "isCodeLineValid is case-insensitive.");
        Assert(!NclArtemisLegacyCompat.GuiAcceptsCodeLine("0 00100000 11223344 "), "A trailing space is a third space.");
        Assert(!NclArtemisLegacyCompat.GuiAcceptsCodeLine(" 0 00100000 11223344"), "A leading space is a third space.");
        Assert(!NclArtemisLegacyCompat.GuiAcceptsCodeLine("0\t00100000 11223344"), "A tab is not accepted.");
        var gui = NclArtemisLegacyCompat.GuiLines(string.Join("\r\n", Modern));
        Assert(gui.Count == Modern.Length && gui[4] == "0 00100010 55667788 " && gui[6].Length == 0 && gui[7].Length == 0,
            "GuiLines strips comments in code lines, keeps their newlines and never trims.");
        var header = NclArtemisLegacyCompat.GuiLines("Name /* x */\n0\n0 00000000 00 /* y");
        Assert(header[0] == "Name /* x */" && header[2] == "0 00000000 00 ",
            "Comments are stripped from code lines only; an unterminated comment runs to the end.");
    }

    private static void Findings()
    {
        var text = string.Join("\n", Modern);
        var gui = NclArtemisLegacyCompat.GuiLines(text);
        var document = NclParser.ReadText(text, "synthetic.ncl", NclDialect.ArtemisPs3);
        var found = document.Cheats
            .SelectMany(cheat => NclArtemisLegacyCompat.Analyze(gui, cheat))
            .Select(item => $"{item.Kind}@{item.Line}:{item.R3Config}/{item.LegacyArtemis}")
            .ToArray();
        string[] expected =
        [
            "LineDropped@5:0 00100010 55667788/0 00100010 55667788 ",
            "ValueDiffers@9:3CC04B18/3CC06B18",
            "AddressDiffers@14:0010004C/0010006C",
            "LineDropped@15:0 00100030 01020304/0 00100030 01020304 ",
            // main.c:529 takes the 8 characters "0100050 "; the space decodes as 0xF0.
            "AddressTokenLength@16:00100050/010005F0",
            "LineBufferOverflow@20:101/100"
        ];
        Assert(found.SequenceEqual(expected), "Unexpected D7 findings:\n" + string.Join("\n", found));

        var netCheat = NclParser.ReadText(text, "synthetic.ncl", NclDialect.NetCheat453);
        Assert(netCheat.Cheats.All(cheat => NclArtemisLegacyCompat.Analyze(gui, cheat).Count == 0),
            "The NetCheat453 dialect has no legacy Artemis findings.");

        var drifted = document.Cheats[0] with
        {
            Operations = document.Cheats[0].Operations.Select(op => op with { Line = op.Line - 1 }).ToArray()
        };
        Assert(NclArtemisLegacyCompat.Analyze(gui, drifted).All(item => item.Kind == NclArtemisLegacyKind.NotDetermined),
            "A line that does not match its source must be NotDetermined, never guessed.");
    }

    // The D7 measurement (turn 3, scripts/d7-characterize.ps1) realigned the
    // drifting parser lines by search; after D8 the parser lines are exact.
    private static void Corpus()
    {
        var zipPath = Path.Combine(FindRepo(), "App", "Data", "ncl.zip");
        var ops = new Dictionary<NclArtemisLegacyKind, int>();
        var cheats = new Dictionary<NclArtemisLegacyKind, int>();
        var converted = new Dictionary<NclArtemisLegacyKind, int>();
        int directOps = 0, directCheats = 0, decodeCheats = 0, decodeConverted = 0;
        using var archive = ZipFile.OpenRead(zipPath);
        foreach (var entry in archive.Entries.Where(item => item.FullName.EndsWith(".ncl", StringComparison.OrdinalIgnoreCase)))
        {
            string text;
            using (var stream = entry.Open())
            using (var memory = new MemoryStream())
            {
                stream.CopyTo(memory);
                text = NclCorpusReader.DecodeText(memory.ToArray(), out _);
            }

            var gui = NclArtemisLegacyCompat.GuiLines(text);
            foreach (var cheat in NclParser.ReadText(text, entry.FullName, NclDialect.ArtemisPs3).Cheats)
            {
                var direct = cheat.Operations.OfType<NclDirectWrite>().Count();
                if (direct == 0)
                {
                    continue;
                }

                directOps += direct;
                directCheats++;
                var findings = NclArtemisLegacyCompat.Analyze(gui, cheat);
                var lowered = NclStaticLowerer.Lower(cheat).IsOk;
                foreach (var group in findings.GroupBy(item => item.Kind))
                {
                    ops[group.Key] = ops.GetValueOrDefault(group.Key) + group.Count();
                    cheats[group.Key] = cheats.GetValueOrDefault(group.Key) + 1;
                    converted[group.Key] = converted.GetValueOrDefault(group.Key) + (lowered ? 1 : 0);
                }

                if (findings.Any(item => item.Kind is NclArtemisLegacyKind.ValueDiffers or
                        NclArtemisLegacyKind.AddressDiffers or NclArtemisLegacyKind.AddressTokenLength))
                {
                    decodeCheats++;
                    decodeConverted += lowered ? 1 : 0;
                }
            }
        }

        var summary = string.Join("; ", Enum.GetValues<NclArtemisLegacyKind>().Select(kind =>
            $"{kind}={ops.GetValueOrDefault(kind)}/{cheats.GetValueOrDefault(kind)}/{converted.GetValueOrDefault(kind)}"));
        Console.WriteLine($"D7 corpus (ops/cheats/converted): directwrite ops {directOps}, cheats {directCheats}; {summary}; decode cheats {decodeCheats}/{decodeConverted}");
        Assert(directOps == 80316 && directCheats == 22463, $"Opcode-0 corpus totals changed: {directOps}/{directCheats}.");
        Assert(summary == "LineDropped=1036/218/218; LineBufferOverflow=223/119/116; ValueDiffers=1/1/1; AddressDiffers=17/15/11; AddressTokenLength=9/9/9; NotDetermined=0/0/0",
            "D7 corpus findings changed: " + summary);
        Assert(decodeCheats == 25 && decodeConverted == 21, $"D7-CAT cheats changed: {decodeCheats}/{decodeConverted}.");
    }

    private static string FindRepo()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (Directory.Exists(Path.Combine(dir.FullName, "App", "Ctrl")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        throw new InvalidOperationException("Repository root with App/Ctrl was not found.");
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }
}
