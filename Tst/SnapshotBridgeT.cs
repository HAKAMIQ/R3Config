using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using R3Config.Mdl;
using R3Config.PineHelper;
using R3Config.Svc;
using R3Config.Svc.Discovery;

namespace R3Config.Tests;

// Snapshot and identity bridge, and Cheat Discovery end to end through it.
// Every byte comes from SyntheticGame behind FakePineServer on an ephemeral
// loopback port; nothing here can reach a real emulator.
internal static partial class SnapshotBridgeT
{
    private static readonly PineLimits Fast = new()
    {
        ConnectTimeout = TimeSpan.FromSeconds(1),
        BatchDeadline = TimeSpan.FromMilliseconds(700),
        SessionDeadline = TimeSpan.FromSeconds(20),
        BatchesPerIdentityCheck = 4
    };

    public static void Run()
    {
        var root = Path.Combine(Path.GetTempPath(), "R3SnapshotBridge-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            RequestRules();
            Wire().GetAwaiter().GetResult();
            Acquisition(root).GetAwaiter().GetResult();
            Holes(root).GetAwaiter().GetResult();
            Rejections(root).GetAwaiter().GetResult();
            BootChanges(root).GetAwaiter().GetResult();
            Cancellation(root).GetAwaiter().GetResult();
            FieldGate(root).GetAwaiter().GetResult();
            HelperProcess(root).GetAwaiter().GetResult();
            Scenarios(root).GetAwaiter().GetResult();
            Authoring(root).GetAwaiter().GetResult();
            CodeAuthoring(root).GetAwaiter().GetResult();
            Assert(Directory.EnumerateFiles(root).All(path => path.EndsWith(".log", StringComparison.Ordinal)),
                "No snapshot may be written to disk.");
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    private static void RequestRules()
    {
        var game = new SyntheticGame().Key;
        GuestSnapshotRequest Request(params GuestScanRange[] ranges) => new(game, ranges);
        GuestSnapshotRules.Validate(Request(new GuestScanRange(0x1000, 8), new GuestScanRange(0x1008, 8)));
        Error(GuestSnapshotError.InvalidRequest, () => GuestSnapshotRules.Validate(Request()), "No range");
        Error(GuestSnapshotError.InvalidRequest, () => GuestSnapshotRules.Validate(Request(new GuestScanRange(0x1000, 0))), "An empty range");
        Error(GuestSnapshotError.InvalidRequest, () => GuestSnapshotRules.Validate(
            Request(new GuestScanRange(0x1000, 16), new GuestScanRange(0x1008, 8))), "Overlapping ranges");
        Error(GuestSnapshotError.InvalidRequest, () => GuestSnapshotRules.Validate(
            Request(new GuestScanRange(0x2000, 8), new GuestScanRange(0x1000, 8))), "Descending ranges");
        Error(GuestSnapshotError.InvalidRequest, () => GuestSnapshotRules.Validate(
            Request(new GuestScanRange(uint.MaxValue, 2))), "A range beyond 32 bits");
        Error(GuestSnapshotError.LimitExceeded, () => GuestSnapshotRules.Validate(
            Request(new GuestScanRange(0, GuestSnapshotRules.MaxBytes), new GuestScanRange(0x7000_0000, 1))), "Too many bytes");
        Error(GuestSnapshotError.LimitExceeded, () => GuestSnapshotRules.Validate(
            Request(Enumerable.Range(0, GuestSnapshotRules.MaxRanges + 1).Select(index => new GuestScanRange((uint)index * 8, 4)).ToArray())),
            "Too many ranges");
        Error(GuestSnapshotError.InvalidRequest, () => GuestSnapshotRules.Validate(
            Request(new GuestScanRange(0, 8)) with { Game = game with { PpuHash = game.PpuHash.ToUpperInvariant() } }), "A PPU hash in another form");
        Error(GuestSnapshotError.InvalidRequest, () => GuestSnapshotRules.Validate(
            Request(new GuestScanRange(0, 8)) with { Code = new GuestScanRange(0x1004, 8) }), "Unaligned code");
    }

    private static async Task Wire()
    {
        var game = new SyntheticGame().Key;
        var data = new GuestSnapshotData(
            game, "Title \u0645", "RPCS3 v0-fake", true,
            [new GuestSnapshotRegion(0x1000, new byte[] { 1, 2, 3 })], [new GuestScanRange(0x1003, 5)], null, 3, 2);
        using var stream = new MemoryStream();
        await GuestSnapshotWire.WriteAsync(stream, data, CancellationToken.None);
        var bytes = stream.ToArray();
        var read = await GuestSnapshotWire.ReadAsync(new MemoryStream(bytes), CancellationToken.None);
        Assert(GuestSnapshotRules.Digest(read) == GuestSnapshotRules.Digest(data) && read.Title == data.Title && read.Paused,
            "A snapshot crosses the pipe unchanged.");

        // One batch after the other uses one array; two at once never do.
        var memory = new GuestBatchMemory();
        async Task<(GuestSnapshotData Data, byte[] Array)> Into() =>
            await GuestSnapshotWire.ReadAsync(new MemoryStream(bytes), memory, CancellationToken.None) is var batch &&
            MemoryMarshal.TryGetArray(batch.Readable[0].Bytes, out var part) ? (batch, part.Array!) : throw new InvalidOperationException();
        var (one, first) = await Into();
        var (two, other) = await Into();
        Assert(first != other, "Bytes still in use are not written over.");
        one.Memory!.Dispose();
        one.Memory.Dispose();
        var (three, again) = await Into();
        var (_, fresh) = await Into();
        Assert(first == again && fresh != first && fresh != other, "A finished batch leaves its array to one other batch.");
        two.Memory!.Dispose();
        three.Memory!.Dispose();
        await ErrorAsync(GuestSnapshotError.ProtocolFailed,
            () => GuestSnapshotWire.ReadAsync(new MemoryStream(bytes[..^1]), memory, CancellationToken.None), "A cut batch");
        Assert((await Into()).Array == first, "A failed batch gives its array back.");
        var tampered = (byte[])bytes.Clone();
        tampered[^1] ^= 1;
        async Task Broken(byte[] wire, string what) => await ErrorAsync(
            GuestSnapshotError.ProtocolFailed, () => GuestSnapshotWire.ReadAsync(new MemoryStream(wire), CancellationToken.None), what);
        await Broken(tampered, "A changed byte");
        await Broken(bytes[..^1], "A missing byte");
        await Broken([.. bytes, 0], "An extra byte");
        await Broken([], "An empty stream");
        await Broken(Encoding.UTF8.GetBytes("{}\n"), "A header without a format");
        await Broken(Enumerable.Repeat((byte)'x', GuestSnapshotWire.MaxHeaderBytes + 10).ToArray(), "An endless header");
        var oversized = Encoding.UTF8.GetString(bytes).Replace("\"Length\":3}", "\"Length\":" + (GuestSnapshotRules.MaxBytes + 1) + "}", StringComparison.Ordinal);
        await ErrorAsync(GuestSnapshotError.LimitExceeded,
            () => GuestSnapshotWire.ReadAsync(new MemoryStream(Encoding.UTF8.GetBytes(oversized)), CancellationToken.None),
            "An oversized region before allocation");

        var plan = new GuestSnapshotPlan(5000, new GuestSnapshotRequest(game, [new GuestScanRange(0x1000, 8)], new GuestScanRange(0x10000, 8)), true);
        var line = GuestSnapshotWire.WritePlan(plan);
        var parsed = GuestSnapshotWire.ReadPlan(line);
        Assert(parsed is { Port: 5000, Synthetic: true } && parsed.Request.Ranges.SequenceEqual(plan.Request.Ranges) &&
               parsed.Request.Code == plan.Request.Code && parsed.Request.Game == game, "A plan crosses the pipe unchanged.");
        Assert(GuestSnapshotWire.ReadPlan(null) is null && GuestSnapshotWire.ReadPlan("{") is null && GuestSnapshotWire.ReadPlan("{}") is null &&
               GuestSnapshotWire.ReadPlan(line.Replace("5000", "0", StringComparison.Ordinal)) is null,
            "An unreadable plan is refused.");
    }

    private static async Task Acquisition(string root)
    {
        await using var rig = new Rig(root, "acquire", pauseGame: true);
        var snapshot = await rig.Session.AcquireAsync(null, CancellationToken.None);
        Assert(snapshot.IsComplete && snapshot.Consistency == SnapshotConsistency.Paused && snapshot.Sequence == 1 &&
               snapshot.Provenance == CheatProvenance.SyntheticFixture && rig.Session.IsCurrent(snapshot),
            "A paused game gives one complete, current snapshot.");
        var word = new byte[4];
        Assert(snapshot.TryRead(rig.Game.Ammo, word) && BinaryPrimitives.ReadUInt32BigEndian(word) == 30, "Guest bytes stay big-endian.");
        Assert(!snapshot.TryRead(0x5000_0000, word), "An address outside the request is unread, not zero.");
        Assert(snapshot.CodeSha256 is { Length: 64 } && !snapshot.TryRead(SyntheticGame.CodeStart, word),
            "Code is hashed and its bytes are not kept unless requested as a range.");
        Assert(rig.Server.CommandsSeen.All(command => Enum.IsDefined((PineCommand)command)), "Only read commands are sent.");

        rig.Server.Status = PineEmuStatus.Running;
        var second = await rig.Session.AcquireAsync(snapshot, CancellationToken.None);
        Assert(second.Consistency == SnapshotConsistency.Running && second.Sequence == 2 && second.Session == snapshot.Session &&
               second.Id != snapshot.Id && second.ContentSha256 == snapshot.ContentSha256 && second.Boot == snapshot.Boot,
            "A running game is marked so; one boot is one session with separate snapshots.");
        rig.Session.Invalidate();
        Assert(!rig.Session.IsCurrent(second), "An invalidated session has no current snapshot.");
        Assert(snapshot.TryRead(rig.Game.Ammo, word), "A later snapshot leaves an earlier one alone.");
        snapshot.Dispose();
        await ThrowsAsync<ObjectDisposedException>(
            () => Task.FromResult(snapshot.TryRead(rig.Game.Ammo, word)), "Bytes that were given back are not read.");
        Assert(second.TryRead(rig.Game.Ammo, word), "Disposing one snapshot leaves the others alone.");
        await ErrorAsync(GuestSnapshotError.SessionChanged, () => rig.Session.AcquireAsync(second, CancellationToken.None),
            "Refining an invalidated snapshot");
        var third = await rig.Session.AcquireAsync(null, CancellationToken.None);
        Assert(third.Session == second.Session && third.Generation > second.Generation,
            "Invalidation never makes one boot look like two sessions.");
    }

    private static async Task Holes(string root)
    {
        await using var rig = new Rig(root, "holes", extra: new GuestScanRange(0x3100_0000, 0x3000));
        rig.Server.Map(0x3100_1000, Enumerable.Repeat((byte)0x5A, 0x1000).ToArray());
        var snapshot = await rig.Session.AcquireAsync(null, CancellationToken.None);
        Assert(!snapshot.IsComplete &&
               snapshot.Unreadable.SequenceEqual([new GuestScanRange(0x3100_0000, 0x1000), new GuestScanRange(0x3100_2000, 0x1000)]) &&
               snapshot.Readable.Contains(new GuestScanRange(0x3100_1000, 0x1000)),
            "Unmapped pages are listed, never filled in.");
        var one = new byte[1];
        Assert(!snapshot.TryRead(0x3100_0FFF, one) && snapshot.TryRead(0x3100_1000, one) && one[0] == 0x5A, "A hole reads as unreadable.");
        var scan = MemoryScanner.First(snapshot.TryRead, rig.Session.Request.Ranges, new MemoryScanFormat(MemoryValueType.Unsigned32),
            new MemoryScanFilter(MemoryScanKind.Exact, Word(30)), 4);
        Assert(scan.Unread > 0, "The scan counts the unread part.");

        // A reader that silently drops a hole is rejected as incomplete.
        var honest = new PineSnapshotReader(rig.Server.Port, Fast);
        foreach (var fault in new Func<GuestSnapshotData, GuestSnapshotData>[]
                 {
                     data => data with { Unreadable = [] },
                     data => data with { Readable = data.Readable.Skip(1).ToArray() },
                     data => data with { Unreadable = [.. data.Unreadable, new GuestScanRange(0x4000_0000, 8)] },
                     data => data with { CodeSha256 = null }
                 })
        {
            var session = new GuestSnapshotSession(
                new TamperedReader(honest, fault), rig.Probe, rig.Session.Request, CheatProvenance.SyntheticFixture);
            await ErrorAsync(GuestSnapshotError.Incomplete, () => session.AcquireAsync(null, CancellationToken.None), "A partial snapshot");
        }
    }

    private static async Task Rejections(string root)
    {
        foreach (var (name, arrange, error) in new (string, Action<Rig>, GuestSnapshotError)[]
                 {
                     ("serial", rig => rig.Server.Serial = "BLES00001", GuestSnapshotError.IdentityMismatch),
                     ("version", rig => rig.Server.AppVersion = "02.00", GuestSnapshotError.IdentityMismatch),
                     ("hash", rig => rig.Server.Uuid = "PPU-" + new string('9', 40), GuestSnapshotError.IdentityMismatch),
                     ("stopped", rig => rig.Server.Status = PineEmuStatus.Shutdown, GuestSnapshotError.IdentityMismatch),
                     ("log-version", rig => rig.Game.WriteBoot(rig.LogPath, "0:00:01.000000", version: "02.00"), GuestSnapshotError.NoRunningBoot),
                     ("log-hash", rig => rig.Game.WriteBoot(rig.LogPath, "0:00:01.000000", hash: new string('9', 40)), GuestSnapshotError.IdentityMismatch),
                     ("no-process", rig => rig.Process = null, GuestSnapshotError.NoRunningBoot),
                     ("byte-order", rig => rig.Server.BigEndianRead64 = true, GuestSnapshotError.ProtocolFailed),
                     ("switch", rig => rig.Server.Script = (batch, _) =>
                     {
                         if (batch == 4)
                         {
                             rig.Server.Serial = "BLES00001";
                         }

                         return FakePineAction.Normal;
                     }, GuestSnapshotError.IdentityMismatch),
                     ("partial-reply", rig => rig.Server.Script = (_, commands) => commands.Contains((byte)PineCommand.Read64)
                         ? new FakePineAction(FakePineActionKind.Close, [21, 0, 0, 0, 0, 1, 2])
                         : FakePineAction.Normal, GuestSnapshotError.ProtocolFailed),
                     ("stall", rig => rig.Server.Script = (batch, _) =>
                         batch == 4 ? new FakePineAction(FakePineActionKind.Stall) : FakePineAction.Normal, GuestSnapshotError.ProtocolFailed),
                     ("unmapped-midway", rig => rig.Server.Script = (_, commands) =>
                     {
                         if (commands.Contains((byte)PineCommand.Read64))
                         {
                             rig.Server.Unmap(SyntheticGame.ModuleStart);
                         }

                         return FakePineAction.Normal;
                     }, GuestSnapshotError.ProtocolFailed)
                 })
        {
            await using var rig = new Rig(root, "reject-" + name);
            arrange(rig);
            await ErrorAsync(error, () => rig.Session.AcquireAsync(null, CancellationToken.None), name);
            Assert(!rig.Server.CommandsSeen.Contains((byte)PineCommand.Read64) ||
                   name is "byte-order" or "switch" or "partial-reply" or "stall" or "unmapped-midway",
                "A wrong identity is refused before any memory is read: " + name);
        }

        // A server that does not call itself a fake is never read as a fixture.
        await using (var rig = new Rig(root, "reject-provenance"))
        {
            rig.Server.Version = "RPCS3 v0.0.41-20000";
            await ErrorAsync(GuestSnapshotError.IdentityMismatch, () => rig.Session.AcquireAsync(null, CancellationToken.None),
                "A real-looking server in a synthetic session");
            Assert(!rig.Server.CommandsSeen.Any(command => command <= 0x03), "Its memory is not read at all.");
            var relabeled = new GuestSnapshotSession(
                new TamperedReader(new PineSnapshotReader(rig.Server.Port, Fast), data => data with { ServerVersion = "RPCS3 v1" }),
                rig.Probe, rig.Session.Request, CheatProvenance.SyntheticFixture);
            rig.Server.Version = "RPCS3 v0.0.0-fake";
            await ErrorAsync(GuestSnapshotError.ProvenanceMismatch, () => relabeled.AcquireAsync(null, CancellationToken.None),
                "The session checks the provenance again");
        }
    }

    private static async Task BootChanges(string root)
    {
        // Same game, same PINE identity, restarted while its memory is read.
        await using (var rig = new Rig(root, "reboot-during"))
        {
            rig.Server.Script = (_, commands) =>
            {
                if (commands.Contains((byte)PineCommand.Read64))
                {
                    rig.Server.Script = null;
                    rig.Game.AppendBoot(rig.LogPath, "0:05:00.000000");
                }

                return FakePineAction.Normal;
            };
            await ErrorAsync(GuestSnapshotError.BootChanged, () => rig.Session.AcquireAsync(null, CancellationToken.None),
                "A same-game reboot during the read");
            Assert((await rig.Session.AcquireAsync(null, CancellationToken.None)).Boot.BootOffset > 0, "The new boot can be read afterwards.");
        }

        // Rebooted, or another emulator process, between First and Next.
        foreach (var change in new Action<Rig>[]
                 {
                     rig => rig.Game.AppendBoot(rig.LogPath, "0:05:00.000000"),
                     rig => rig.Game.WriteBoot(rig.LogPath, "0:00:02.000000"),
                     rig => rig.Process = (rig.Process!.Value.ProcessId + 1, rig.Process.Value.StartedUtc),
                     rig => rig.Process = (rig.Process!.Value.ProcessId, rig.Process.Value.StartedUtc.AddSeconds(1))
                 })
        {
            await using var rig = new Rig(root, "reboot-between-" + Guid.NewGuid().ToString("N"));
            var first = await rig.Session.AcquireAsync(null, CancellationToken.None);
            var batches = rig.Server.Batches;
            change(rig);
            await ErrorAsync(GuestSnapshotError.SessionChanged, () => rig.Session.AcquireAsync(first, CancellationToken.None),
                "Refining across boots");
            Assert(rig.Server.Batches == batches && !rig.Session.IsCurrent(first), "Nothing is read for a boot that is gone.");
            var next = await rig.Session.AcquireAsync(null, CancellationToken.None);
            Assert(next.Session != first.Session && next.Generation > first.Generation, "Another boot is another session.");
        }

        // The log gained ordinary lines: still the same boot.
        await using (var rig = new Rig(root, "same-boot"))
        {
            var first = await rig.Session.AcquireAsync(null, CancellationToken.None);
            File.AppendAllText(rig.LogPath, "0:00:09.000000 sys: ordinary line\n");
            Assert((await rig.Session.AcquireAsync(first, CancellationToken.None)).Session == first.Session, "A growing log is not a new boot.");
        }

        // Invalidated by its owner while the read is running.
        await using (var rig = new Rig(root, "invalidated"))
        {
            rig.Server.Script = (_, commands) =>
            {
                if (commands.Contains((byte)PineCommand.Read64))
                {
                    rig.Session.Invalidate();
                }

                return FakePineAction.Normal;
            };
            await ErrorAsync(GuestSnapshotError.SessionChanged, () => rig.Session.AcquireAsync(null, CancellationToken.None),
                "A session invalidated during the read");
        }
    }

    private static async Task Cancellation(string root)
    {
        await using (var rig = new Rig(root, "cancel"))
        {
            using var cancel = new CancellationTokenSource();
            rig.Server.Script = (batch, _) =>
            {
                if (batch != 4)
                {
                    return FakePineAction.Normal;
                }

                cancel.Cancel();
                return new FakePineAction(FakePineActionKind.Stall);
            };
            var busy = rig.Session.AcquireAsync(null, cancel.Token);
            await ThrowsAsync<InvalidOperationException>(() => rig.Session.AcquireAsync(null, CancellationToken.None),
                "One acquisition at a time.");
            var watch = Stopwatch.StartNew();
            await ThrowsAsync<OperationCanceledException>(() => busy, "A cancelled read publishes nothing.");
            Assert(watch.Elapsed < TimeSpan.FromSeconds(3), "Cancellation does not wait for a stalled server.");
        }

        await using (var rig = new Rig(root, "cancel-last"))
        {
            using var cancel = new CancellationTokenSource();
            var identities = 0;
            rig.Server.Script = (_, commands) =>
            {
                if (commands.Contains((byte)PineCommand.Id) && ++identities == 2)
                {
                    cancel.Cancel();
                }

                return FakePineAction.Normal;
            };
            var session = new GuestSnapshotSession(
                new PineSnapshotReader(rig.Server.Port, Fast with { BatchesPerIdentityCheck = 1024 }),
                rig.Probe, rig.Session.Request, CheatProvenance.SyntheticFixture);
            await ThrowsAsync<OperationCanceledException>(() => session.AcquireAsync(null, cancel.Token),
                "Cancelled after the last memory read: still nothing is published.");
        }

        await using (var rig = new Rig(root, "timeout"))
        {
            rig.Server.Script = (batch, _) => batch == 3 ? new FakePineAction(FakePineActionKind.Stall) : FakePineAction.Normal;
            var session = new GuestSnapshotSession(
                new PineSnapshotReader(rig.Server.Port, Fast with { BatchDeadline = TimeSpan.FromSeconds(30) }),
                rig.Probe, rig.Session.Request, CheatProvenance.SyntheticFixture, timeout: TimeSpan.FromMilliseconds(400));
            await ErrorAsync(GuestSnapshotError.TimedOut, () => session.AcquireAsync(null, CancellationToken.None), "The session timeout");
        }

        await using (var rig = new Rig(root, "limits"))
        {
            var session = new GuestSnapshotSession(
                new PineSnapshotReader(rig.Server.Port, Fast with { MaxBatches = 2 }), rig.Probe, rig.Session.Request, CheatProvenance.SyntheticFixture);
            await ErrorAsync(GuestSnapshotError.LimitExceeded, () => session.AcquireAsync(null, CancellationToken.None), "The batch limit");
        }
    }

    // The field path refuses before it looks at a process, a log or a server.
    private static async Task FieldGate(string root)
    {
        await using var rig = new Rig(root, "field");
        var observed = 0;
        var probe = new CountingProbe(rig.Probe, () => observed++);
        var reader = new PineSnapshotReader(rig.Server.Port, Fast);
        var blocked = new GuestSnapshotSession(reader, probe, rig.Session.Request, CheatProvenance.Field);
        await ErrorAsync(GuestSnapshotError.FieldNotAuthorized, () => blocked.AcquireAsync(null, CancellationToken.None), "An unauthorized field session");
        Assert(observed == 0 && rig.Server.Batches == 0, "Nothing is observed or connected without authorization.");
        Assert(GuestFieldAuthorization.FromOwner(null) is null && GuestFieldAuthorization.FromOwner("yes") is null &&
               GuestFieldAuthorization.FromOwner(GuestFieldAuthorization.Phrase.ToLowerInvariant()) is null,
            "Only the exact owner phrase authorizes.");

        // Even an authorized field session never records a test server.
        var authorized = new GuestSnapshotSession(
            reader, probe, rig.Session.Request, CheatProvenance.Field, GuestFieldAuthorization.FromOwner(GuestFieldAuthorization.Phrase));
        await ErrorAsync(GuestSnapshotError.IdentityMismatch, () => authorized.AcquireAsync(null, CancellationToken.None), "A fake server as field evidence");
        Assert(!rig.Server.CommandsSeen.Any(command => command <= 0x03), "Its memory is not read.");
    }

    private static async Task HelperProcess(string root)
    {
        var exe = Path.Combine(AppContext.BaseDirectory, "R3PineHelper.exe");
        var foreign = LiveHelpers();
        await using (var rig = new Rig(root, "process", pauseGame: true))
        {
            GuestSnapshotSession Through(IGuestSnapshotReader reader, TimeSpan? timeout = null) =>
                new(reader, rig.Probe, rig.Session.Request, CheatProvenance.SyntheticFixture, timeout: timeout);
            var direct = await rig.Session.AcquireAsync(null, CancellationToken.None);
            var child = await Through(new GuestSnapshotHelper(exe, rig.Server.Port)).AcquireAsync(null, CancellationToken.None);
            Assert(child.ContentSha256 == direct.ContentSha256 && child.CodeSha256 == direct.CodeSha256 && child.Session == direct.Session &&
                   child.Consistency == SnapshotConsistency.Paused, "The helper process and the in-process session return the same snapshot.");

            rig.Server.Serial = "BLES00001";
            await ErrorAsync(GuestSnapshotError.IdentityMismatch,
                () => Through(new GuestSnapshotHelper(exe, rig.Server.Port)).AcquireAsync(null, CancellationToken.None), "The exit code names the cause");
            rig.Server.Serial = rig.Game.Key.Serial;

            // Cancelled while the server stalls: the process is gone after the call.
            using var cancel = new CancellationTokenSource();
            rig.Server.Script = (_, commands) =>
            {
                if (!commands.Contains((byte)PineCommand.Read64))
                {
                    return FakePineAction.Normal;
                }

                cancel.Cancel();
                return new FakePineAction(FakePineActionKind.Stall);
            };
            var watch = Stopwatch.StartNew();
            await ThrowsAsync<OperationCanceledException>(
                () => Through(new GuestSnapshotHelper(exe, rig.Server.Port)).AcquireAsync(null, cancel.Token), "Cancelling ends the helper.");
            var elapsed = watch.Elapsed;
            var left = LiveHelpers().Except(foreign).ToArray();
            Assert(left.Length == 0, "No helper process may outlive its call: " + string.Join(", ", left));
            Assert(elapsed < TimeSpan.FromSeconds(5), $"Cancelling must not wait for the server ({elapsed.TotalSeconds:F1}s).");
        }

        await using (var rig = new Rig(root, "process-off"))
        {
            var port = rig.Server.Port;
            await rig.Server.DisposeAsync();
            var session = new GuestSnapshotSession(
                new GuestSnapshotHelper(exe, port), rig.Probe, rig.Session.Request, CheatProvenance.SyntheticFixture);
            await ErrorAsync(GuestSnapshotError.Unavailable, () => session.AcquireAsync(null, CancellationToken.None), "No server");
            var missing = new GuestSnapshotSession(
                new GuestSnapshotHelper(Path.Combine(root, "missing.exe"), port), rig.Probe, rig.Session.Request, CheatProvenance.SyntheticFixture);
            await ErrorAsync(GuestSnapshotError.Unavailable, () => missing.AcquireAsync(null, CancellationToken.None), "No helper");
        }

        Console.WriteLine("C PASS: requests, wire format, acquisition, holes, identity, reboot, cancellation, limits, field gate, helper process.");

        // Windows can still list a process for a moment after it ended, so only
        // running ones count.
        static HashSet<int> LiveHelpers()
        {
            var ids = new HashSet<int>();
            foreach (var process in Process.GetProcessesByName("R3PineHelper"))
            {
                using (process)
                {
                    if (!process.HasExited)
                    {
                        ids.Add(process.Id);
                    }
                }
            }

            return ids;
        }
    }

    private static ReadOnlyMemory<byte> Word(uint value)
    {
        var bytes = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(bytes, value);
        return bytes;
    }

    private static void Error(GuestSnapshotError error, Action action, string what)
    {
        try
        {
            action();
        }
        catch (GuestSnapshotException ex)
        {
            Assert(ex.Error == error, $"{what} must fail as {error}, not {ex.Error}.");
            return;
        }

        throw new InvalidOperationException($"{what} must fail as {error}.");
    }

    private static async Task ErrorAsync(GuestSnapshotError error, Func<Task> action, string what)
    {
        try
        {
            await action();
        }
        catch (GuestSnapshotException ex)
        {
            Assert(ex.Error == error, $"{what} must fail as {error}, not {ex.Error}: {ex.Message}");
            return;
        }

        throw new InvalidOperationException($"{what} must fail as {error}.");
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

        throw new InvalidOperationException(message);
    }

    private static void Assert(bool condition, string message) => TestAssert.Assert(condition, message);

    private sealed class TamperedReader(IGuestSnapshotReader inner, Func<GuestSnapshotData, GuestSnapshotData> fault) : IGuestSnapshotReader
    {
        public async Task<GuestSnapshotData> ReadAsync(GuestSnapshotRequest request, bool synthetic, CancellationToken cancellationToken) =>
            fault(await inner.ReadAsync(request, synthetic, cancellationToken));
    }

    private sealed class CountingProbe(IGuestBootProbe inner, Action onObserve) : IGuestBootProbe
    {
        public Task<GuestBootObservation?> ObserveAsync(CancellationToken cancellationToken)
        {
            onObserve();
            return inner.ObserveAsync(cancellationToken);
        }
    }
}
