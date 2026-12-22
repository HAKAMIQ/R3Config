using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using R3Config.Mdl;
using R3Config.PineHelper;
using R3Config.Svc;

namespace R3Config.Tests;

// D3(a) helper, fake server only (PINE-HELPER-CONTRACT.md section 8). No test
// here may reach a real RPCS3: every session targets FakePineServer on an
// ephemeral loopback port.
internal static class PineHelperT
{
    private const uint CodeStart = 0x00010000;
    private const uint CodeSize = 0x2000;
    private const uint DataStart = 0x00012000;
    private static readonly byte[] Original = [0x01, 0x02, 0x03, 0x04, 0xA0, 0xA1, 0xA2, 0xA3];
    private static readonly byte[] Replacement = [0x60, 0x00, 0x00, 0x00, 0x60, 0x00, 0x00, 0x00];
    private static readonly byte[] Marker = Encoding.ASCII.GetBytes("SYNTHETIC-CODE-MARKER");
    private static readonly JsonSerializerOptions EnumJson = new() { Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() } };

    private static readonly PineLimits Fast = new()
    {
        ConnectTimeout = TimeSpan.FromSeconds(1),
        BatchDeadline = TimeSpan.FromMilliseconds(700),
        SessionDeadline = TimeSpan.FromSeconds(20)
    };

    public static void Run()
    {
        Allowlist();
        Parser();
        Plans();
        BootBinding();
        Sessions().GetAwaiter().GetResult();
        ReplayBounds().GetAwaiter().GetResult();
        Isolation();
        Process(Path.Combine(AppContext.BaseDirectory, "R3PineHelper.exe"));
        Console.WriteLine("PINE helper PASS (allowlist, parser, plans, fake-server sessions and faults, isolation, process lifecycle, hostile input).");
    }

    // Every check that needs only the helper's file, so the shipped one can be
    // given the same input: R3Test.exe --pine-helper-exe <path>.
    public static void RunShipped(string exe)
    {
        Process(exe);
        GdbWatchT.ThroughTheHelper(exe);
        Console.WriteLine($"SHIPPED_HELPER sha256={Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(exe)))} PASS (read-only commands, hostile input, exit codes, write watch).");
    }

    private static void Process(string exe)
    {
        Assert(File.Exists(exe), exe + " must exist.");
        Lifecycle(exe).GetAwaiter().GetResult();
        Hostile(exe).GetAwaiter().GetResult();
    }

    private static void Allowlist()
    {
        Assert(Enum.GetValues<PineCommand>().Select(value => (byte)value).Order().SequenceEqual(new byte[] { 0x00, 0x01, 0x02, 0x03, 0x08, 0x0B, 0x0C, 0x0D, 0x0E, 0x0F }),
            "The command enum must be exactly the read-only allowlist.");
        foreach (var forbidden in new byte[] { 0x04, 0x05, 0x06, 0x07, 0x09, 0x0A, 0x10, 0xFF })
        {
            Throws<PineProtocolException>(() => PineProtocol.BuildRequest([new((PineCommand)forbidden, CodeStart)]),
                $"Command 0x{forbidden:X2} must be refused by the builder.");
        }

        Throws<PineProtocolException>(() => PineProtocol.BuildRequest([new(PineCommand.Status), new(PineCommand.Id)]),
            "Status must be refused inside a batch.");
        Throws<PineProtocolException>(() => PineProtocol.BuildRequest([]), "An empty batch must be refused.");
        Assert(PineProtocol.BuildRequest([new(PineCommand.Status)]).SequenceEqual(new byte[] { 5, 0, 0, 0, 0x0F }), "Status alone frames as 5 bytes.");
        Assert(PineProtocol.BuildRequest([new(PineCommand.Read64, 0x12345678)]).SequenceEqual(new byte[] { 9, 0, 0, 0, 3, 0x78, 0x56, 0x34, 0x12 }),
            "Read64 frames as size, opcode and a little-endian address.");
        Throws<PineProtocolException>(() => PineProtocol.BuildRequest(Enumerable.Repeat(new PineRequest(PineCommand.Read8, 0), 130_000).ToArray()),
            "A request above 650,000 bytes must be refused.");

        // No raw-opcode entry point: the only builder takes typed requests.
        var builders = typeof(PineProtocol).GetMethods().Where(method => method.Name.StartsWith("Build", StringComparison.Ordinal)).ToArray();
        Assert(builders.Length == 1 && builders[0].GetParameters().Single().ParameterType == typeof(IReadOnlyList<PineRequest>),
            "PineProtocol must expose one builder over typed requests only.");
        Assert(typeof(PineRequest).GetConstructors().All(ctor => ctor.GetParameters().First().ParameterType == typeof(PineCommand)),
            "A request can only be made from the allowlist enum.");
    }

    private static void Parser()
    {
        PineRequest[] reads = [new(PineCommand.Read8, 1), new(PineCommand.Read64, 8)];
        var ok = Reply(0, [0xAB], [8, 7, 6, 5, 4, 3, 2, 1]);
        var values = PineProtocol.ParseReply(ok, reads);
        Assert(values[0].Number == 0xAB && values[1].Number == 0x0102030405060708UL, "A fixed-width reply parses exactly.");
        var guest = new byte[8];
        PineProtocol.WriteGuestBytes(values[1].Number, guest);
        Assert(guest.SequenceEqual(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 }), "Read64 converts to guest big-endian bytes.");

        Throws<PineProtocolException>(() => PineProtocol.ParseReply(ok.AsSpan(0, 4), reads), "A reply shorter than its header fails.");
        var badSize = (byte[])ok.Clone();
        badSize[0]++;
        Throws<PineProtocolException>(() => PineProtocol.ParseReply(badSize, reads), "A size field that disagrees with the reply fails.");
        Assert(Catch<PineProtocolException>(() => PineProtocol.ParseReply(new byte[] { 5, 0, 0, 0, 0xFF }, reads)).BatchFailed,
            "IPC_FAIL is reported as a failed batch.");
        Throws<PineProtocolException>(() => PineProtocol.ParseReply(Reply(1, [0xAB], [8, 7, 6, 5, 4, 3, 2, 1]), reads), "An unknown result code fails.");
        Throws<PineProtocolException>(() => PineProtocol.ParseReply(Reply(0, [0xAB], [8, 7, 6, 5, 4, 3, 2, 1], [9]), reads), "Trailing bytes fail.");
        Throws<PineProtocolException>(() => PineProtocol.ParseReply(Reply(0, [0xAB], [8, 7, 6, 5]), reads), "A short value fails.");
        Throws<PineProtocolException>(() => PineProtocol.CheckDeclaredSize(0x7FFF_FFFF, reads), "An oversized size field fails before allocation.");
        Throws<PineProtocolException>(() => PineProtocol.CheckDeclaredSize(4, reads), "A size field below the header fails.");

        PineRequest[] id = [new(PineCommand.Id)];
        Assert(PineProtocol.ParseReply(Reply(0, Str("BLUS30001")), id)[0].Text == "BLUS30001", "A string reply parses.");
        Throws<PineProtocolException>(() => PineProtocol.ParseReply(Reply(0, Str("BLUS30001"), [9]), id),
            "Trailing bytes after a variable-width reply fail (only the parser can see them).");
        Throws<PineProtocolException>(() => PineProtocol.ParseReply(Reply(0, [0, 0, 0, 0]), id), "A zero-length string fails.");
        Throws<PineProtocolException>(() => PineProtocol.ParseReply(Reply(0, Str(new string('A', 256))), id), "A string over 256 bytes fails.");
        Throws<PineProtocolException>(() => PineProtocol.ParseReply(Reply(0, [3, 0, 0, 0, (byte)'A', (byte)'B', (byte)'C']), id), "A string without NUL fails.");
        Throws<PineProtocolException>(() => PineProtocol.ParseReply(Reply(0, [3, 0, 0, 0, (byte)'A', 0, 0]), id), "An embedded NUL fails.");
        Throws<PineProtocolException>(() => PineProtocol.ParseReply(Reply(0, Str("BLUS3000é")), id), "A non-ASCII serial fails.");
        Assert(PineProtocol.ParseReply(Reply(0, Str("Café")), [new(PineCommand.Title)])[0].Text == "Café", "A title may be UTF-8 display text.");
        Throws<PineProtocolException>(() => PineProtocol.ParseReply(Reply(0, [3, 0, 0, 0]), [new(PineCommand.Status)]), "An unknown status fails.");
    }

    private static void Plans()
    {
        var plan = Plan(1);
        PinePlanValidator.Validate(plan, Fast);
        Throws<PinePlanException>(() => PinePlanValidator.Validate(plan with { Port = 0 }, Fast), "Port 0 is invalid.");
        Throws<PinePlanException>(() => PinePlanValidator.Validate(plan with { Serial = "BLUS3000" }, Fast), "A malformed serial is invalid.");
        Throws<PinePlanException>(() => PinePlanValidator.Validate(plan with { PpuHash = "PPU-xyz" }, Fast), "A malformed PPU hash is invalid.");
        Throws<PinePlanException>(() => PinePlanValidator.Validate(plan with { CodeStart = CodeStart + 4 }, Fast), "Code must start on a page.");
        Throws<PinePlanException>(() => PinePlanValidator.Validate(plan with { Finds = [plan.Finds[0] with { Replacement = "00" }] }, Fast),
            "Patterns of different lengths are invalid.");
        Throws<PinePlanException>(() => PinePlanValidator.Validate(plan with { Finds = [plan.Finds[0] with { Original = "0102030a0b0c0d0e" }] }, Fast),
            "Lower-case hex is not a decoded definition.");
        Throws<PineLimitException>(() => PinePlanValidator.Validate(plan, Fast with { MaxCodeBytes = 0x1000 }), "The code size limit applies.");
        Throws<PineLimitException>(() => PinePlanValidator.Validate(plan with { Finds = [plan.Finds[0] with { Stop = 0x08000000 }] }, Fast),
            "The window size limit applies.");
    }

    private static void BootBinding()
    {
        var plan = Plan(1);
        var first = new NclLiveSessionSnapshot(
            NclLiveSessionState.Verified, plan.Serial, plan.AppVersion, [plan.PpuHash[4..]], [], false, 100)
        {
            SessionId = Guid.NewGuid()
        };
        var before = new PineBootObservation(42, DateTime.UtcNow, first);
        var after = before with { Log = first with { Offset = 120 } };
        Assert(PineBootBinding.IsSameBoot(plan, before, after), "Matching process and uninterrupted boot bind evidence.");
        Assert(!PineBootBinding.IsSameBoot(plan, before, after with { Log = after.Log with { SessionId = Guid.NewGuid() } }),
            "A same-game reboot with identical PINE identities must be rejected by its log observation.");
        Assert(!PineBootBinding.IsSameBoot(plan, before, after with { Log = after.Log with { SessionStopped = true } }),
            "A stopped boot cannot bind evidence.");
        Assert(!PineBootBinding.IsSameBoot(plan, before, after with { ProcessStartedUtc = after.ProcessStartedUtc.AddSeconds(1) }),
            "A reused PID cannot bind evidence.");
    }

    private static async Task Sessions()
    {
        // Happy path: two matches in code, none outside, an unmapped tail.
        await using (var server = Server())
        {
            var evidence = await PineSession.CollectAsync(Plan(server.Port), Fast with { BatchesPerIdentityCheck = 2 }, CancellationToken.None);
            var find = evidence.Finds.Single();
            Assert(find.MatchesInCode.SequenceEqual([CodeStart + 0x40, CodeStart + 0x800]) && find.OccurrencesOutsideCode == 0,
                "Matches inside code and none outside.");
            Assert(find.UnreadWindowRanges.SequenceEqual([new PineRange(0x14000, 0x16007)]), "The unmapped window tail is reported as unread.");
            Assert(find.ModelWrites.Select(write => write.Address).SequenceEqual([CodeStart + 0x40, CodeStart + 0x800]) && find.ModelWrites.All(write => write.Applied),
                "The PRX model replay writes both code matches.");
            var code = Code();
            Assert(evidence.CodeSha256 == Convert.ToHexString(SHA256.HashData(code)), "The code hash is of the bytes read.");
            Replacement.CopyTo(code, 0x40);
            Replacement.CopyTo(code, 0x800);
            Assert(evidence.ModelAfterCodeSha256 == Convert.ToHexString(SHA256.HashData(code)), "The after-image hash is the code with both writes.");
            Assert(evidence.IdentityBefore == evidence.IdentityAfter && evidence.IdentityChecks > 2 && evidence.Rpcs3Version == "RPCS3 v0.0.0-fake",
                "Identity is checked before, between batch groups and after.");
            Assert(evidence.MappedPages.SequenceEqual([new PineRange(CodeStart, 0x14000)]), "The page map is the mapped probe result.");
            Assert(server.CommandsSeen.All(command => Enum.IsDefined((PineCommand)command)) &&
                   !server.CommandsSeen.Any(command => command is >= 0x04 and <= 0x07 or 0x09 or 0x0A),
                "The server must never see a write or state command.");
            var json = JsonSerializer.Serialize(evidence);
            Assert(!json.Contains(Convert.ToHexString(Marker), StringComparison.OrdinalIgnoreCase) &&
                   !json.Contains(Convert.ToBase64String(Marker), StringComparison.Ordinal) && json.Length < 4096,
                "Evidence must not carry image bytes.");
        }

        // A pattern in data memory is counted outside code.
        await using (var server = Server(data: true))
        {
            var evidence = await PineSession.CollectAsync(Plan(server.Port), Fast, CancellationToken.None);
            Assert(evidence.Finds[0].OccurrencesOutsideCode == 1, "An occurrence in data memory is counted outside code.");
        }

        await Expect<PineIdentityException>(server => server.Serial = "BLES00001", null, "Identity A must match the plan.");
        await Expect<PineIdentityException>(null, (server, batch, _) =>
        {
            if (batch == 6)
            {
                server.Serial = "BLES00001";
            }

            return FakePineAction.Normal;
        }, "A game switch between identity checks fails.");
        await Expect<PineIdentityException>(null, (server, batch, _) =>
        {
            if (batch == 6)
            {
                server.Status = PineEmuStatus.Shutdown;
            }

            return FakePineAction.Normal;
        }, "A game stopped mid-read fails.");
        await Expect<PineIdentityException>(null, (server, batch, _) =>
        {
            if (batch == 6)
            {
                server.Title = "Other";
            }

            return FakePineAction.Normal;
        }, "A title change fails.");
        await Expect<PineProtocolException>(null, (_, _, commands) =>
            commands.Contains((byte)PineCommand.Read64) ? new FakePineAction(FakePineActionKind.Raw, [5, 0, 0, 0, 0xFF]) : FakePineAction.Normal,
            "An IPC_FAIL reply mid-read discards everything.");
        await Expect<PineProtocolException>(null, (_, _, commands) =>
            commands.Contains((byte)PineCommand.Read64) ? new FakePineAction(FakePineActionKind.Close, [21, 0, 0, 0, 0, 1, 2]) : FakePineAction.Normal,
            "A partial reply followed by a disconnect fails.");
        await Expect<PineProtocolException>(null, (_, batch, _) =>
            batch == 3 ? new FakePineAction(FakePineActionKind.Raw, [0xFF, 0xFF, 0xFF, 0x7F, 0]) : FakePineAction.Normal,
            "An oversized size field fails.");
        await Expect<PineProtocolException>(null, (_, batch, _) =>
            batch == 1 ? new FakePineAction(FakePineActionKind.Raw, [6, 0, 0, 0, 0, 9]) : FakePineAction.Normal,
            "A malformed identity reply fails.");
        await Expect<PineProtocolException>(null, (_, batch, _) =>
            batch == 4 ? new FakePineAction(FakePineActionKind.Stall) : FakePineAction.Normal,
            "A stalled batch fails at its deadline.");
        await Expect<PineProtocolException>(server => server.BigEndianRead64 = true, null, "A byte-order disagreement fails closed.");
        await Expect<PineProtocolException>(server =>
        {
            server.Unmap(CodeStart);
            server.Map(CodeStart, new byte[CodeSize]);
        }, null, "A code segment of palindromic words cannot confirm the byte order.");
        await Expect<PineProtocolException>(server => server.Busy = true, null, "Another client holding the server fails at the deadline.");
        await Expect<PineLimitException>(null, null, "The batch limit applies.", Fast with { MaxBatches = 3 });
        await Expect<PineLimitException>(null, null, "Match evidence is capped during the scan.",
            Fast with { MaxMatchesAcrossFinds = 1 });

        // Cancellation: a stalled batch is abandoned when the caller cancels.
        await using (var server = Server())
        {
            server.Script = (batch, _) => batch == 3 ? new FakePineAction(FakePineActionKind.Stall) : FakePineAction.Normal;
            using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(250));
            var watch = Stopwatch.StartNew();
            await ThrowsAsync<OperationCanceledException>(
                () => PineSession.CollectAsync(Plan(server.Port), Fast with { BatchDeadline = TimeSpan.FromSeconds(10) }, cancel.Token),
                "Cancellation must stop a stalled session.");
            Assert(watch.Elapsed < TimeSpan.FromSeconds(5), "Cancellation must not wait for the batch deadline.");
        }

        // Server off: nothing listens on the port.
        var closed = new TcpListener(IPAddress.Loopback, 0);
        closed.Start();
        var port = ((IPEndPoint)closed.LocalEndpoint).Port;
        closed.Stop();
        await ThrowsAsync<PineUnavailableException>(() => PineSession.CollectAsync(Plan(port), Fast, CancellationToken.None), "No server means unavailable.");

        // The identity gap: a reboot of the same game between A and B is not
        // visible to PINE. Only the parent's RPCS3.log session marker can catch it.
        await using (var server = Server(data: true))
        {
            server.Script = (batch, _) =>
            {
                if (batch == 8)
                {
                    // Same identity, new boot: the data bytes are different.
                    server.Unmap(DataStart);
                    server.Map(DataStart, new byte[0x2000]);
                }

                return FakePineAction.Normal;
            };
            var evidence = await PineSession.CollectAsync(Plan(server.Port), Fast, CancellationToken.None);
            Assert(evidence.IdentityBefore == evidence.IdentityAfter && evidence.Finds[0].OccurrencesOutsideCode == 0,
                "Identity cannot reveal a same-game reboot; the evidence must be bound to the log session marker.");
        }
    }

    private static void Isolation()
    {
        var helper = typeof(PineSession).Assembly;
        var references = helper.GetReferencedAssemblies().Select(name => name.Name).ToArray();
        Assert(references.Contains("R3Core") && !references.Contains("R3Config") && !references.Any(name => name!.StartsWith("Presentation", StringComparison.Ordinal)),
            "The helper may use R3Core only: no App, no WPF.");
        foreach (var product in new[] { typeof(R3Config.Svc.NclParser).Assembly, typeof(R3Config.Vm.NclImportVm).Assembly })
        {
            Assert(!product.GetReferencedAssemblies().Any(name => name.Name == "R3PineHelper"),
                $"{product.GetName().Name} must not reference the PINE helper.");
        }

        var root = FindRepo();
        foreach (var project in new[] { Path.Combine("App", "R3App.csproj"), Path.Combine("Core", "R3Core.csproj") })
        {
            Assert(!File.ReadAllText(Path.Combine(root, project)).Contains("PineHelper", StringComparison.Ordinal),
                $"{project} must not reference the PINE helper.");
        }

        Assert(!File.ReadAllText(Path.Combine(root, "R3Cfg.slnx")).Contains("PineHelper", StringComparison.Ordinal),
            "The helper stays outside the product solution: it is packaged beside the program, not built into it.");
        var source = string.Join("\n", Directory.EnumerateFiles(Path.Combine(root, "Script", "PineHelper"), "*.cs").Select(File.ReadAllText));
        foreach (var forbidden in new[] { "OpenProcess", "ReadProcessMemory", "WriteProcessMemory", "IPAddress.Any", "Dns.", "File.Write", "ipc.yml" })
        {
            Assert(!source.Contains(forbidden, StringComparison.Ordinal), $"The helper source must not contain '{forbidden}'.");
        }
    }

    private static async Task Lifecycle(string exe)
    {
        await using (var server = Server())
        {
            var (code, stdout, _) = await RunHelper(exe, Plan(server.Port), closeAfter: null);
            Assert(code == 0, $"The helper must exit 0 on a clean session, got {code}.");
            var evidence = JsonSerializer.Deserialize<PineEvidence>(stdout.Trim(), EnumJson);
            Assert(evidence is not null && evidence.Finds[0].MatchesInCode.Count == 2, "The helper prints one evidence JSON.");
            OnlyReads(server, 5, "a clean session");
        }

        var closed = new TcpListener(IPAddress.Loopback, 0);
        closed.Start();
        var port = ((IPEndPoint)closed.LocalEndpoint).Port;
        closed.Stop();
        Assert((await RunHelper(exe, Plan(port), closeAfter: null)).Code == 6, "No server must exit 6.");
        Assert((await RunHelper(exe, Plan(port) with { Serial = "bad" }, closeAfter: null)).Code == 1, "An invalid plan must exit 1.");

        await using (var server = Server())
        {
            server.Script = (batch, _) => batch == 2 ? new FakePineAction(FakePineActionKind.Stall) : FakePineAction.Normal;
            var watch = Stopwatch.StartNew();
            var (code, stdout, _) = await RunHelper(exe, Plan(server.Port), closeAfter: TimeSpan.FromMilliseconds(300));
            Assert(code == 4 && stdout.Length == 0 && watch.Elapsed < TimeSpan.FromSeconds(4),
                $"Closing stdin must cancel with exit 4 and no output (got {code} after {watch.Elapsed.TotalSeconds:F1}s).");
        }
    }

    // Input that asks for a write. Unknown arguments and broken plans never open
    // a connection; unknown fields of a valid plan change nothing that is sent.
    private static async Task Hostile(string exe)
    {
        await using var server = Server();
        var plan = JsonSerializer.Serialize(Plan(server.Port));
        foreach (var args in new string[][] { ["--write", "0x10000", "60000000"], ["--poke"], ["--snapshot", "--write"], ["--savestate"], ["--write-watch", "--force"] })
        {
            Assert((await RunHelper(exe, plan, null, args)).Code == 1, $"The arguments '{string.Join(' ', args)}' must be refused.");
        }

        foreach (var line in new[] { "{\"Command\":4,\"Address\":65536,\"Value\":1610612736}", "M10000,4:60000000", "\u0009\0\0\0\u0006", "[]", "null" })
        {
            Assert((await RunHelper(exe, line, null)).Code == 1, $"The input '{line}' must be refused.");
        }

        Assert(server.Batches == 0, "Refused input must not reach the server.");
        var added = plan[..^1] + ",\"Command\":6,\"Writes\":[{\"Address\":65536,\"Value\":1610612736}],\"SaveState\":1}";
        var (code, _, error) = await RunHelper(exe, added, null);
        Assert(code is 0 or 1, $"Unknown plan fields are ignored or refused, got {code}: {error}");
        OnlyReads(server, code == 0 ? 5 : 0, "a plan with write fields");
    }

    // PINE writes are 0x04-0x07 and save states 0x09-0x0A.
    private static void OnlyReads(FakePineServer server, int atLeast, string what)
    {
        var allowed = Enum.GetValues<PineCommand>().Select(value => (byte)value).ToHashSet();
        Assert(server.CommandsSeen.Count >= Math.Min(atLeast, 3) && server.CommandsSeen.All(allowed.Contains),
            $"The server must see read commands only in {what}: {string.Join(' ', server.CommandsSeen.Select(value => $"{value:X2}"))}.");
    }

    // ---- helpers ----------------------------------------------------------------

    private static Task<(int Code, string Stdout, string Stderr)> RunHelper(string exe, PinePlan plan, TimeSpan? closeAfter) =>
        RunHelper(exe, JsonSerializer.Serialize(plan), closeAfter);

    private static async Task<(int Code, string Stdout, string Stderr)> RunHelper(string exe, string line, TimeSpan? closeAfter, params string[] arguments)
    {
        var start = new ProcessStartInfo(exe, arguments)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        using var process = System.Diagnostics.Process.Start(start)!;
        try
        {
            try
            {
                await process.StandardInput.WriteLineAsync(line);
                await process.StandardInput.FlushAsync();
            }
            catch (IOException)
            {
                // It refused its arguments and ended before it read a line.
            }

            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            if (closeAfter is { } delay)
            {
                await Task.Delay(delay);
                process.StandardInput.Close();
            }

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await process.WaitForExitAsync(timeout.Token);
            if (closeAfter is null)
            {
                try
                {
                    process.StandardInput.Close();
                }
                catch (IOException)
                {
                }
            }

            return (process.ExitCode, await stdout, await stderr);
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill();
            }
        }
    }

    private static async Task Expect<TException>(
        Action<FakePineServer>? arrange,
        Func<FakePineServer, int, IReadOnlyList<byte>, FakePineAction>? script,
        string message,
        PineLimits? limits = null)
        where TException : Exception
    {
        await using var server = Server();
        arrange?.Invoke(server);
        if (script is not null)
        {
            server.Script = (batch, commands) => script(server, batch, commands);
        }

        await ThrowsAsync<TException>(
            () => PineSession.CollectAsync(Plan(server.Port), limits ?? Fast with { BatchesPerIdentityCheck = 2 }, CancellationToken.None),
            message);
    }

    // G15.2: the model replay is bounded and cancellable. A modeled write that
    // reaches the next PRX chunk creates a match the scan of the unmodified
    // code never counted; it must spend the same match budget, and a session
    // cancelled after its last read must publish nothing.
    private static async Task ReplayBounds()
    {
        byte[] original = [0x11, 0x22, 0x33, 0x44];
        byte[] replacement = [0x55, 0x11, 0x22, 0x33];
        var code = new byte[CodeSize];
        Marker.CopyTo(code, 0x10);
        original.CopyTo(code, 0xFFB);
        code[0xFFF] = 0x44;
        PinePlan ChainPlan(int port) => Plan(port) with
        {
            Finds = [new PineFindPlan(9, CodeStart, CodeStart + 0x1100, 0, Convert.ToHexString(original), Convert.ToHexString(replacement))]
        };

        FakePineServer ChainServer()
        {
            var server = new FakePineServer();
            server.Map(CodeStart, (byte[])code.Clone());
            server.Map(DataStart, new byte[0x2000]);
            return server;
        }

        // Control: a budget that covers the replay-only match keeps it.
        await using (var server = ChainServer())
        {
            var evidence = await PineSession.CollectAsync(ChainPlan(server.Port), Fast with { MaxMatchesAcrossFinds = 2 }, CancellationToken.None);
            var find = evidence.Finds.Single();
            Assert(find.MatchesInCode.SequenceEqual([CodeStart + 0xFFB]) &&
                   find.ModelWrites.Select(write => write.Address).SequenceEqual([CodeStart + 0xFFB, CodeStart + 0xFFC]),
                "The scan sees one code match; the chained replay models a second, replay-only write.");
        }

        // The scan's one match fits a budget of one; the replay-only match
        // does not, and the whole session is rejected without evidence.
        await using (var server = ChainServer())
        {
            await ThrowsAsync<PineLimitException>(
                () => PineSession.CollectAsync(ChainPlan(server.Port), Fast with { MaxMatchesAcrossFinds = 1 }, CancellationToken.None),
                "Replay-only matches spend the scan's match budget.");
        }

        // Cancelled when the final identity check arrives, after every read:
        // the completed reads and replay are never published.
        await using (var server = ChainServer())
        {
            using var cancel = new CancellationTokenSource();
            var identityBatches = 0;
            server.Script = (_, commands) =>
            {
                if (commands.Contains((byte)PineCommand.Id) && ++identityBatches == 2)
                {
                    cancel.Cancel();
                }

                return FakePineAction.Normal;
            };
            await ThrowsAsync<OperationCanceledException>(
                () => PineSession.CollectAsync(
                    ChainPlan(server.Port),
                    Fast with { MaxMatchesAcrossFinds = 2, BatchesPerIdentityCheck = 1024 },
                    cancel.Token),
                "A session cancelled after its last read publishes no evidence.");
            Assert(identityBatches >= 2, "The cancellation fired at the final identity check.");
        }

        // Cancelled while the replay computes: the scan of one large segment
        // must stop inside its loop, not run to its end and then notice.
        var image = NclGuestImage.Create([new NclGuestRegion(CodeStart, new byte[64 << 20], NclGuestRegionClass.ImmutableCode)]);
        var definition = new NclFindReplaceDefinition(CodeStart, CodeStart + (64u << 20), 0, original, replacement);
        using (var cancel = new CancellationTokenSource())
        {
            NclFindReplaceTrace? finished = null;
            var started = false;
            var replay = Task.Run(() =>
            {
                Volatile.Write(ref started, true);
                finished = NclFindReplaceReference.Run(definition, image, NclChunkReadPolicy.Faithful, 16, cancel.Token);
            });
            SpinWait.SpinUntil(() => Volatile.Read(ref started));
            await Task.Delay(20);
            Assert(!replay.IsCompleted, "The replay must still be computing when it is cancelled.");
            await cancel.CancelAsync();
            await ThrowsAsync<OperationCanceledException>(() => replay, "A cancelled replay stops inside its CPU work.");
            Assert(finished is null, "A cancelled replay returns no trace.");
        }
    }

    private static FakePineServer Server(bool data = false)
    {
        var server = new FakePineServer();
        server.Map(CodeStart, Code());
        var memory = new byte[0x2000];
        if (data)
        {
            Original.CopyTo(memory, 0x100);
        }

        server.Map(DataStart, memory);
        return server;
    }

    private static byte[] Code()
    {
        var code = new byte[CodeSize];
        Marker.CopyTo(code, 0x10);
        Original.CopyTo(code, 0x40);
        Original.CopyTo(code, 0x800);
        return code;
    }

    private static PinePlan Plan(int port) => new(
        port,
        "BLUS30001",
        "01.00",
        "PPU-" + new string('a', 40),
        CodeStart,
        CodeSize,
        [new PineFindPlan(7, CodeStart, 0x16000, 0, Convert.ToHexString(Original), Convert.ToHexString(Replacement))]);

    private static byte[] Reply(byte result, params byte[][] parts)
    {
        var body = parts.SelectMany(part => part).ToArray();
        var reply = new byte[5 + body.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(reply, (uint)reply.Length);
        reply[4] = result;
        body.CopyTo(reply, 5);
        return reply;
    }

    private static byte[] Str(string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        var output = new byte[4 + bytes.Length + 1];
        BinaryPrimitives.WriteUInt32LittleEndian(output, (uint)bytes.Length + 1);
        bytes.CopyTo(output, 4);
        return output;
    }

    private static void Throws<TException>(Action action, string message)
        where TException : Exception => Catch<TException>(action, message);

    private static TException Catch<TException>(Action action, string message = "")
        where TException : Exception
    {
        try
        {
            action();
        }
        catch (TException ex)
        {
            return ex;
        }

        throw new InvalidOperationException("Expected " + typeof(TException).Name + ": " + message);
    }

    private static async Task ThrowsAsync<TException>(Func<Task> action, string message)
        where TException : Exception
    {
        try
        {
            await action();
        }
        catch (TException)
        {
            return;
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"Expected {typeof(TException).Name}, got {ex.GetType().Name}: {ex.Message} ({message})");
        }

        throw new InvalidOperationException("Expected " + typeof(TException).Name + ": " + message);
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
