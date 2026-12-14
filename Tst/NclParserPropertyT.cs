using System.IO;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using FsCheck;
using FsCheck.Fluent;
using Microsoft.FSharp.Core;
using R3Config.Mdl;
using R3Config.Svc;

namespace R3Config.Tests;

// Property-based tests (FsCheck 3.6) for NclParser.ReadText. They complement,
// never replace, the corpus parity and hardening regressions (NclCorpusT,
// NclHardeningT, NclSemanticT). Round-trip is not tested: the parser has no
// NCL writer, only the RPCS3 YAML emitter.
//
// Reproduction: every run prints its seed. Default runs use a fixed seed so
// RelTest stays deterministic; R3_FSCHECK_SEED=<ulong> replays a seed and
// R3_FSCHECK_SEED=random explores a new one. A failure reports the seed and
// FsCheck's shrunk counterexample.
internal static class NclParserPropertyT
{
    private const ulong DefaultSeed = 20261214UL;
    private const int MaxTest = 300;

    public static void Run()
    {
        var seed = ResolveSeed();
        Console.WriteLine($"NclParser properties: FsCheck seed={seed} (replay with R3_FSCHECK_SEED={seed}).");

        Property(seed, "robustness: arbitrary text never throws in either dialect", Prop.ForAll(
            Arb.From(NoisyText()),
            text =>
            {
                _ = NclParser.ReadText(text, "p.ncl", NclDialect.NetCheat453);
                _ = NclParser.ReadText(text, "p.ncl", NclDialect.ArtemisPs3);
                return true;
            }));

        Property(seed, "determinism: the same text parses to the same document", Prop.ForAll(
            Arb.From(Document()),
            text => Canon(NclParser.ReadText(text, "p.ncl"), keepLines: true) ==
                    Canon(NclParser.ReadText(text, "p.ncl"), keepLines: true)));

        Property(seed, "line endings and a leading BOM do not change the document", Prop.ForAll(
            Arb.From(Document()),
            text =>
            {
                var expected = Canon(NclParser.ReadText(text, "p.ncl"), keepLines: true);
                return Canon(NclParser.ReadText(text.Replace("\n", "\r\n", StringComparison.Ordinal), "p.ncl"), keepLines: true) == expected &&
                       Canon(NclParser.ReadText(text.Replace('\n', '\r'), "p.ncl"), keepLines: true) == expected &&
                       Canon(NclParser.ReadText("\uFEFF" + text, "p.ncl"), keepLines: true) == expected;
            }));

        Property(seed, "duplicates: a repeated cheat block is kept once per occurrence, unchanged", Prop.ForAll(
            Arb.From(Block()),
            Arb.From(Gen.Choose(2, 5)),
            (block, count) =>
            {
                var single = NclParser.ReadText(block, "p.ncl").Cheats;
                var repeated = NclParser.ReadText(string.Concat(Enumerable.Repeat(block, count)), "p.ncl").Cheats;
                return single.Count == 1 &&
                       repeated.Count == count &&
                       repeated.All(cheat => Canon(cheat, keepLines: false) == Canon(single[0], keepLines: false));
            }));

        Property(seed, "order: reordering independent blocks reorders the cheats and nothing else", Prop.ForAll(
            Arb.From(Gen.ListOf(Block()).Select(list => list.Take(6).ToList()).Where(list => list.Count >= 2)),
            blocks =>
            {
                var forward = NclParser.ReadText(string.Concat(blocks), "p.ncl").Cheats
                    .Select(cheat => Canon(cheat, keepLines: false)).ToList();
                var reversed = NclParser.ReadText(string.Concat(Enumerable.Reverse(blocks)), "p.ncl").Cheats
                    .Select(cheat => Canon(cheat, keepLines: false)).Reverse().ToList();
                return forward.SequenceEqual(reversed, StringComparer.Ordinal);
            }));

        Property(seed, "invalid input: a bad state, address or value marks the cheat as an error with its code", Prop.ForAll(
            Arb.From(InvalidBlock()),
            invalid =>
            {
                var cheat = NclParser.ReadText(invalid.Text, "p.ncl").Cheats.Single();
                // A rejected op line is kept only as an unsupported op (raw text,
                // never written); NclVerifier and NclStaticLowerer refuse HasErr cheats.
                return cheat.HasErr &&
                       cheat.Diags.Any(diag => diag.Severity == NclDiagSev.Error && diag.Code == invalid.Code) &&
                       cheat.Operations
                           .Where(op => invalid.OpLevel && op.Raw.Contains(invalid.BadToken, StringComparison.Ordinal))
                           .All(op => op is NclUnsupportedOp);
            }));

        VerifyInputBoundary();
        Console.WriteLine("NclParser property tests PASS (6 properties + input boundary).");
    }

    // The 2 MiB bound counts UTF-8 bytes: the limit itself is accepted, one more byte is rejected.
    private static void VerifyInputBoundary()
    {
        const int limit = 2 * 1024 * 1024;
        var atLimit = new string('x', limit);
        _ = NclParser.ReadText(atLimit, "edge.ncl");

        var rejected = false;
        try
        {
            _ = NclParser.ReadText(atLimit + "x", "edge.ncl");
        }
        catch (InvalidDataException)
        {
            rejected = true;
        }

        var multiByteRejected = false;
        try
        {
            // U+00E9 is two UTF-8 bytes: half the characters, the same byte count plus one.
            _ = NclParser.ReadText(new string('\u00E9', limit / 2) + "x", "edge.ncl");
        }
        catch (InvalidDataException)
        {
            multiByteRejected = true;
        }

        if (!rejected || !multiByteRejected)
        {
            throw new InvalidOperationException(
                "NclParser must reject text one UTF-8 byte over its 2 MiB bound with InvalidDataException.");
        }
    }

    private static ulong ResolveSeed()
    {
        var value = Environment.GetEnvironmentVariable("R3_FSCHECK_SEED");
        if (string.IsNullOrWhiteSpace(value))
        {
            return DefaultSeed;
        }

        return value.Equals("random", StringComparison.OrdinalIgnoreCase)
            ? (ulong)Random.Shared.NextInt64(1, long.MaxValue)
            : ulong.Parse(value, NumberStyles.None, CultureInfo.InvariantCulture);
    }

    private static void Property(ulong seed, string name, Property property)
    {
        var config = Config.QuickThrowOnFailure
            .WithMaxTest(MaxTest)
            .WithQuietOnSuccess(true)
            .WithReplay(FSharpOption<Replay>.Some(new Replay(new Rnd(seed), FSharpOption<int>.None)));
        try
        {
            Check.One(name, config, property);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException(
                $"NclParser property failed: {name}. Seed {seed} (R3_FSCHECK_SEED={seed}).{Environment.NewLine}{ex.Message}",
                ex);
        }
    }

    // ---- generators -------------------------------------------------------

    private static readonly string[] Names = ["Infinite Health", "Max Money", "Moon Jump", "x", "Ünïcödé ✓", "60 FPS"];

    private static Gen<string> Hex(int length) =>
        Gen.ArrayOf(Gen.Elements("0123456789ABCDEF".ToCharArray()), length).Select(chars => new string(chars));

    private static Gen<string> OpLine() =>
        Gen.OneOf(
            Hex(8).SelectMany(address => Hex(8), (address, value) => $"0 {address} {value}"),
            Hex(8).SelectMany(address => Hex(2), (address, value) => $"0 {address} {value}"),
            Hex(8).SelectMany(address => Gen.Elements("1.5", "-2", "100", "0.25", "3.4028235e38"), (address, value) => $"2 {address} {value}"));

    private static Gen<string> Block() =>
        from name in Gen.Elements(Names)
        from state in Gen.Elements("0", "1")
        from author in Gen.Elements("x", "Author", "R3")
        from ops in Gen.ListOf(OpLine()).Select(list => list.Take(5).ToList()).Where(list => list.Count > 0)
        select $"{name}\n{state}\n{author}\n{string.Join("\n", ops)}\n#\n";

    private static Gen<string> Document() =>
        Gen.ListOf(Block()).Select(blocks => string.Concat(blocks.Take(5)));

    private sealed record Invalid(string Text, string BadToken, string Code, bool OpLevel);

    private static Gen<Invalid> InvalidBlock() =>
        Gen.OneOf(
            from bad in Gen.Elements("2", "yes", "-1", "on")
            select new Invalid($"Bad State\n{bad}\nx\n0 00100000 3860000A\n#\n", bad, "NCL002", OpLevel: false),
            from bad in Gen.Elements("0010000Z", "GGGGGGGG", "10000000000000000")
            select new Invalid($"Bad Address\n0\nx\n0 {bad} 00\n#\n", bad, "NCL011", OpLevel: true),
            from bad in Gen.Elements("GG", "Z", "0x", "HELLO")
            select new Invalid($"Bad Value\n0\nx\n0 00100000 {bad}\n#\n", "00100000 " + bad, "NCL011", OpLevel: true));

    private static Gen<string> NoisyText()
    {
        var alphabet = Gen.Elements("0123456789ABCDEFabcdefZ #{}[]/\\\r\n\t .-+,:;=\"'é✓\uFEFF".ToCharArray());
        var noise = Gen.ArrayOf(alphabet).Select(chars => new string(chars));
        return Gen.OneOf(
            noise,
            Document(),
            from document in Document()
            from cut in Gen.Choose(0, 400)
            select document[..Math.Min(cut, document.Length)],
            from document in Document()
            from junk in noise
            select document + junk);
    }

    // ---- canonical form ---------------------------------------------------

    private static readonly JsonSerializerOptions CanonOptions = new() { WriteIndented = false };
    private static readonly Regex LineField = new("\"Line\":-?\\d+,?", RegexOptions.CultureInvariant);

    private static string Canon(NclDoc document, bool keepLines)
    {
        var text = new StringBuilder()
            .Append(document.Format).Append('|').Append(document.Dialect).Append('|')
            .AppendJoin(';', document.Diags.Select(diag => JsonSerializer.Serialize(diag, CanonOptions)))
            .Append("||")
            .AppendJoin("||", document.Cheats.Select(cheat => Canon(cheat, keepLines: true)))
            .ToString();
        return keepLines ? text : LineField.Replace(text, string.Empty);
    }

    private static string Canon(NclCheat cheat, bool keepLines)
    {
        var text = new StringBuilder()
            .Append(cheat.Name).Append('|').Append(cheat.ConstantWrite).Append('|').Append(cheat.Author).Append('|')
            .Append(cheat.Dialect).Append('|')
            .AppendJoin(';', cheat.Operations.Select(op => JsonSerializer.Serialize(op, op.GetType(), CanonOptions)))
            .Append('|').AppendJoin(';', cheat.Options.Select(option => JsonSerializer.Serialize(option, CanonOptions)))
            .Append('|').AppendJoin(';', cheat.Notes)
            .Append('|').AppendJoin(';', cheat.Diags.Select(diag => JsonSerializer.Serialize(diag, CanonOptions)))
            .Append('|').AppendJoin(',', cheat.RequiredOptionPlaceholderIds)
            .ToString();
        return keepLines ? text : LineField.Replace(text, string.Empty);
    }
}
