using System.Buffers.Binary;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using R3Config.PineHelper;
using R3Config.Svc.Discovery;

namespace R3Config.Tests;

// R3-W helper session against a fake loopback GDB stub that answers like
// rpcs3/Emu/GDB.cpp (5a561078) and replays scripted stops. It records every
// packet, so the test proves the session sends nothing outside its allowlist.
internal static class GdbWatchT
{
    private const uint Decrement = 0x0001_005C;
    private const uint Score = 0x0001_006C;
    private const uint Health = 0x0002_0000;

    public static void Run()
    {
        Allowlist();
        Session();
        CodeMismatch();
        Deadline();
        StopRacesInterrupt();
        PersistentSession();
        AbandonedSession();
        ThroughTheHelper(Path.Combine(AppContext.BaseDirectory, "R3PineHelper.exe"));
        Assert(Throws(() => GdbWatchSession.RunAsync(new GdbWatchPlan(1, Health, 4, [new(Decrement, Stw(9, 3, 0))], 5, "resume"), CancellationToken.None).GetAwaiter().GetResult()),
            "Leaving the game running is refused until it is proven safe.");
        Console.WriteLine("PASS: R3-W helper reads registers at Z0 stops, removes its breakpoints, ends as asked and sends no write.");
    }

    private static void Allowlist()
    {
        foreach (var ok in new[] { "qSupported", "?", "qC", "Hg0000000001000000", "g", "p40", "m2000,4", "Z0,1005c,4", "z0,1005c,4", "vCont;c", "vCont;s", "k" })
        {
            Assert(GdbClient.IsAllowed(ok), $"'{ok}' is a read or breakpoint packet.");
        }

        foreach (var bad in new[] { "M2000,4:00000000", "G00", "P9=1", "X2000,4:", "Z2,2000,4", "Z0,1005c,4;cond", "vCont;s;c", "P", "D", "m2000,4\nM" })
        {
            Assert(!GdbClient.IsAllowed(bad), $"'{bad.Replace("\n", "\\n")}' must never be sent.");
        }
    }

    private static void Session()
    {
        using var stub = new FakeStub();
        stub.Memory[Decrement] = Be(Stw(9, 3, 0));
        stub.Memory[Score] = Be(Stw(9, 3, 0));
        stub.Memory[Health] = Be(100);
        // Three decrements of health, then the score store twice at another address.
        for (var v = 99u; v >= 97; v--)
        {
            stub.Stops.Enqueue((Decrement, Regs(r3: Health, r9: v), Health, v + 1));
        }

        stub.Stops.Enqueue((Score, Regs(r3: 0x2_0020, r9: 10), 0x2_0020, 0));
        stub.Stops.Enqueue((Score, Regs(r3: 0x2_0020, r9: 20), 0x2_0020, 10));
        var plan = new GdbWatchPlan(stub.Port, Health, 4, [new(Decrement, Stw(9, 3, 0)), new(Score, Stw(9, 3, 0))], 5, "shutdown",
            MismatchesBeforeDisarm: 2, MaxStopsPerStore: 8, MaxStops: 5);
        var evidence = GdbWatchSession.RunAsync(plan, CancellationToken.None).GetAwaiter().GetResult();
        Assert(evidence.Verdict == nameof(PpuWriteVerdict.OneWriter) && evidence.Writers.Single().StoreAddress == Decrement, "The decrement store is the writer.");
        Assert(evidence.Writers[0] is { TargetHits: 3, Effect: PpuWriteEffect.Decrease, Shared: false }, "Three decreases, exclusive.");
        Assert(evidence.Others.Single() is { StoreAddress: Score, Disarmed: true, OtherHits: 2 }, "The score store was disarmed after two writes elsewhere.");
        Assert(stub.Removed.Contains(Score) && stub.Removed.Contains(Decrement), "Every breakpoint was removed before the end.");
        Assert(stub.Packets.Last() == "k", "The session ended with a graceful shutdown, as planned.");
        Assert(stub.Packets.All(GdbClient.IsAllowed), "Every packet sent is on the allowlist.");
        Assert(evidence is { StepsTried: 2, StepsLanded: 2 }, "Two target writes were single-stepped to read what landed.");
    }

    // A breakpoint stops the game as the deadline's interrupt is sent: the stub
    // reads the next byte as its acknowledge and answers the late 0x03 with an
    // empty packet. The session must stay in step and still clean up.
    private static void StopRacesInterrupt()
    {
        using var stub = new FakeStub { RaceOnInterrupt = true };
        stub.Memory[Decrement] = Be(Stw(9, 3, 0));
        stub.Memory[Health] = Be(100);
        var plan = new GdbWatchPlan(stub.Port, Health, 4, [new(Decrement, Stw(9, 3, 0))], 1, "shutdown");
        var evidence = GdbWatchSession.RunAsync(plan, CancellationToken.None).GetAwaiter().GetResult();
        Assert(!stub.Dropped && stub.Raced, "The raced interrupt did not cost the connection.");
        Assert(evidence.ValueAfter == 100, "The replies stayed in step after the race.");
        Assert(stub.Removed.Contains(Decrement) && stub.Packets.Last() == "k", "Cleaned up and shut down after the race.");
    }

    // --watch-session: two rounds and a cancelled one on a single connection; the
    // game runs on with no breakpoint between them.
    private static void PersistentSession()
    {
        using var stub = new FakeStub();
        stub.Memory[Decrement] = Be(Stw(9, 3, 0));
        stub.Memory[Health] = Be(100);
        using var server = new System.IO.Pipes.AnonymousPipeServerStream(System.IO.Pipes.PipeDirection.Out);
        using var client = new System.IO.Pipes.AnonymousPipeClientStream(System.IO.Pipes.PipeDirection.In, server.ClientSafePipeHandle);
        using var input = new StreamWriter(server) { AutoFlush = true, NewLine = "\n" };
        using var reader = new StreamReader(client);
        using var output = new LineSink();
        var host = Task.Run(() => GdbWatchSessionHost.RunAsync(reader, output));
        string Plan(int seconds) => System.Text.Json.JsonSerializer.Serialize(
            new GdbWatchPlan(stub.Port, Health, 4, [new(Decrement, Stw(9, 3, 0))], seconds, "resume", MaxStops: 2));

        for (var round = 0; round < 2; round++)
        {
            stub.Stops.Enqueue((Decrement, Regs(r3: Health, r9: 99), Health, 100));
            stub.Stops.Enqueue((Decrement, Regs(r3: Health, r9: 98), Health, 99));
            input.WriteLine(Plan(5));
            var result = output.WaitFor("result");
            Assert(result.Contains(nameof(PpuWriteVerdict.OneWriter), StringComparison.Ordinal), $"Round {round + 1} found the writer.");
            output.WaitFor("resumed");
            Assert(stub.Armed.Count == 0, "The game runs on with no breakpoint.");
        }

        input.WriteLine(Plan(60));
        Assert(SpinWait.SpinUntil(() => stub.Armed.Count == 1, TimeSpan.FromSeconds(5)), "The third round is armed.");
        input.WriteLine("cancel");
        Assert(output.WaitFor("error").Contains("\"Code\":4", StringComparison.Ordinal), "The cancel is reported.");
        output.WaitFor("resumed");
        Assert(stub.Armed.Count == 0, "A cancelled round leaves no breakpoint.");
        input.WriteLine("end");
        Assert(host.Wait(TimeSpan.FromSeconds(10)) && host.Result == 0, "The session ends cleanly.");
        Assert(stub.Packets.Count(p => p == "qSupported") == 1 && stub.Packets.Last() == "k" && !stub.Dropped, "One connection served every round.");
        Assert(stub.Packets.All(GdbClient.IsAllowed), "Every session packet is on the allowlist.");
    }

    // The window closes mid-round after a round met other code: the game is never
    // ended, runs on without breakpoints, and the helper holds the connection.
    private static void AbandonedSession()
    {
        using var stub = new FakeStub();
        stub.Memory[Decrement] = Be(Stw(9, 3, 0));
        stub.Memory[Score] = Be(Stw(8, 3, 0));
        stub.Memory[Health] = Be(100);
        using var server = new System.IO.Pipes.AnonymousPipeServerStream(System.IO.Pipes.PipeDirection.Out);
        using var client = new System.IO.Pipes.AnonymousPipeClientStream(System.IO.Pipes.PipeDirection.In, server.ClientSafePipeHandle);
        var input = new StreamWriter(server) { AutoFlush = true, NewLine = "\n" };
        using var reader = new StreamReader(client);
        using var output = new LineSink();
        var host = Task.Run(() => GdbWatchSessionHost.RunAsync(reader, output));
        string Plan(uint store) => System.Text.Json.JsonSerializer.Serialize(
            new GdbWatchPlan(stub.Port, Health, 4, [new(store, Stw(9, 3, 0))], 60, "resume"));

        input.WriteLine(Plan(Score));
        Assert(output.WaitFor("error").Contains("\"Code\":2", StringComparison.Ordinal), "Other code is refused.");
        output.WaitFor("resumed");
        input.WriteLine(Plan(Decrement));
        Assert(SpinWait.SpinUntil(() => stub.Armed.Count == 1, TimeSpan.FromSeconds(5)), "The session still serves after a refusal.");
        input.Dispose();
        output.WaitFor("ended");
        Assert(SpinWait.SpinUntil(() => stub.Last == "vCont;c", TimeSpan.FromSeconds(5)) && stub.Armed.Count == 0, "The game runs on with no breakpoint.");
        Assert(!host.Wait(300) && !stub.Packets.Contains("k"), "The helper holds the connection and never ends the game.");
        stub.CloseClient();
        Assert(host.Wait(TimeSpan.FromSeconds(10)), "The helper ends with the emulator.");
    }

    // The program's own client against the real helper process: two rounds, a
    // cancel and the end of the window, on one connection.
    internal static void ThroughTheHelper(string exe)
    {
        using var stub = new FakeStub();
        stub.Memory[Decrement] = Be(Stw(9, 3, 0));
        stub.Memory[Health] = Be(100);
        using var watch = new WriterWatchHelper(exe, stub.Port);
        var store = new PpuStoreCandidate(Decrement, Stw(9, 3, 0), PpuStoreSource.ReadModifyWrite, PpuValueChange.Decrease, 1, [], null, null, false);
        for (var round = 0; round < 2; round++)
        {
            stub.Stops.Enqueue((Decrement, Regs(r3: Health, r9: 99), Health, 100));
            stub.Stops.Enqueue((Decrement, Regs(r3: Health, r9: 98), Health, 99));
            var report = watch.RunAsync(new WriterWatchPlan(Health, 4, [store], 1), null, CancellationToken.None).GetAwaiter().GetResult();
            Assert(report.Result is { Verdict: PpuWriteVerdict.OneWriter } && report.Result.Writers.Single() is
                   { StoreAddress: Decrement, TargetHits: 2, ConfirmedWrites: > 0, Effect: PpuWriteEffect.Decrease }, "The helper's evidence arrives whole.");
            Assert(PpuWriterDecision.Decide(report.Result, PpuValueChange.Decrease, requireConfirmed: true).DraftAllowed, "It is enough for a draft.");
        }

        using var cancel = new CancellationTokenSource();
        var running = watch.RunAsync(new WriterWatchPlan(Health, 4, [store], 60), null, cancel.Token);
        Assert(SpinWait.SpinUntil(() => stub.Armed.Count == 1, TimeSpan.FromSeconds(5)), "The long round is armed.");
        cancel.Cancel();
        var cancelled = false;
        try
        {
            running.GetAwaiter().GetResult();
        }
        catch (OperationCanceledException)
        {
            cancelled = true;
        }

        Assert(cancelled && stub.Armed.Count == 0 && stub.Last == "vCont;c", "A cancel cleans up and the game runs on.");
        watch.Dispose();
        Assert(!stub.Packets.Contains("k") && stub.Packets.Count(p => p == "qSupported") == 1, "Closing the window never ends the game.");
        Assert(stub.Packets.All(GdbClient.IsAllowed), "The helper process sends no packet outside the allowlist.");
        stub.CloseClient();
    }

    // Collects the session's output lines and waits for the next one of a kind.
    private sealed class LineSink : StringWriter
    {
        private readonly System.Collections.Concurrent.BlockingCollection<string> _lines = [];

        public override Task WriteLineAsync(string? value)
        {
            _lines.Add(value ?? string.Empty);
            return Task.CompletedTask;
        }

        public string WaitFor(string kind)
        {
            while (_lines.TryTake(out var line, TimeSpan.FromSeconds(10)))
            {
                if (line.Contains($"\"Kind\":\"{kind}\"", StringComparison.Ordinal))
                {
                    return line;
                }
            }

            throw new InvalidOperationException($"The session never reported '{kind}'.");
        }
    }

    // Nothing writes the value before the deadline: the running game is
    // interrupted, the breakpoint removed and the session ends with k.
    private static void Deadline()
    {
        using var stub = new FakeStub();
        stub.Memory[Decrement] = Be(Stw(9, 3, 0));
        var plan = new GdbWatchPlan(stub.Port, Health, 4, [new(Decrement, Stw(9, 3, 0))], 1, "shutdown");
        var evidence = GdbWatchSession.RunAsync(plan, CancellationToken.None).GetAwaiter().GetResult();
        Assert(evidence.Verdict == nameof(PpuWriteVerdict.NoWriterSeen) && evidence.Stops == 0, "No stop, no writer.");
        Assert(stub.Interrupted && stub.Removed.Contains(Decrement) && stub.Packets.Last() == "k", "Interrupted, cleaned up and shut down gracefully.");
    }

    private static void CodeMismatch()
    {
        using var stub = new FakeStub();
        stub.Memory[Decrement] = Be(Stw(8, 3, 0));
        var plan = new GdbWatchPlan(stub.Port, Health, 4, [new(Decrement, Stw(9, 3, 0))], 5, "shutdown");
        var refused = false;
        try
        {
            GdbWatchSession.RunAsync(plan, CancellationToken.None).GetAwaiter().GetResult();
        }
        catch (PineIdentityException)
        {
            refused = true;
        }

        Assert(refused && !stub.Packets.Any(p => p.StartsWith("Z0", StringComparison.Ordinal)) && stub.Packets.Last() == "k",
            "Other code in memory: no breakpoint is set and the session still ends with k.");
    }

    private static ulong[] Regs(ulong r3, ulong r9)
    {
        var gprs = new ulong[32];
        gprs[3] = r3;
        gprs[9] = r9;
        return gprs;
    }

    private static uint Stw(int rs, int ra, int offset) => unchecked((36u << 26) | ((uint)rs << 21) | ((uint)ra << 16) | (ushort)(short)offset);

    private static byte[] Be(uint value)
    {
        var bytes = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(bytes, value);
        return bytes;
    }

    private static bool Throws(Action action)
    {
        try
        {
            action();
            return false;
        }
        catch (PinePlanException)
        {
            return true;
        }
    }

    private static void Assert(bool condition, string message) => TestAssert.Assert(condition, message);

    // One client, packets as in GDB.cpp: '+' acks, "$data#cs" frames, S05 stops.
    private sealed class FakeStub : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly Thread _thread;
        private (uint Pc, ulong[] Gprs, uint Ea, uint Old) _current;

        public FakeStub()
        {
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _thread = new Thread(Serve) { IsBackground = true };
            _thread.Start();
        }

        public int Port { get; }
        public Dictionary<uint, byte[]> Memory { get; } = [];
        public Queue<(uint Pc, ulong[] Gprs, uint Ea, uint Old)> Stops { get; } = new();
        public List<string> Packets { get; } = [];
        public HashSet<uint> Armed { get; } = [];
        public HashSet<uint> Removed { get; } = [];
        public bool Interrupted { get; private set; }

        // Stop by breakpoint at the moment the client's interrupt arrives.
        public bool RaceOnInterrupt { get; init; }
        public bool Raced { get; private set; }

        // The client answered a packet with something other than '+'.
        public bool Dropped { get; private set; }

        public string? Last
        {
            get
            {
                lock (Packets)
                {
                    return Packets.LastOrDefault();
                }
            }
        }

        private TcpClient? _client;

        public void CloseClient() => _client?.Close();

        private void Serve()
        {
            try
            {
                using var client = _listener.AcceptTcpClient();
                _client = client;
                using var s = client.GetStream();
                while (true)
                {
                    var packet = Read(s);
                    if (packet is null)
                    {
                        return;
                    }

                    if (packet != "\u0003")
                    {
                        lock (Packets)
                        {
                            Packets.Add(packet);
                        }
                    }

                    s.WriteByte((byte)'+');
                    var reply = Answer(packet, s);
                    if (reply is not null)
                    {
                        Send(s, reply);
                    }
                }
            }
            catch (IOException)
            {
            }
            catch (ObjectDisposedException)
            {
            }
        }

        private string? Answer(string p, NetworkStream s)
        {
            switch (p)
            {
                case "qSupported":
                    return "PacketSize=1200";
                case "qC":
                    return "QC0000000001000000";
                case "k":
                    return null;
                case "\u0003":
                    return "";
                case "vCont;s":
                    Memory[_current.Ea] = Be((uint)_current.Gprs[9]);
                    _current = (_current.Pc + 4, _current.Gprs, _current.Ea, _current.Old);
                    return "S05";
                case "vCont;c":
                    if (RaceOnInterrupt && !Raced)
                    {
                        Raced = SpinWait.SpinUntil(() => s.DataAvailable, TimeSpan.FromSeconds(5));
                        _current = (Decrement, Regs(Health, 99), Health, 100);
                        return "S05";
                    }

                    while (Stops.Count > 0)
                    {
                        _current = Stops.Dequeue();
                        if (Armed.Contains(_current.Pc))
                        {
                            Memory[_current.Ea] = Be(_current.Old);
                            return "S05";
                        }
                    }

                    // Running with nothing armed left to hit: only an interrupt stops it.
                    while (s.ReadByte() is var b and not 0x03)
                    {
                        if (b < 0)
                        {
                            return null;
                        }
                    }

                    Interrupted = true;
                    return "S05";
                case "g":
                    var sb = new StringBuilder();
                    foreach (var r in _current.Gprs)
                    {
                        sb.Append(r.ToString("x16", CultureInfo.InvariantCulture));
                    }

                    sb.Append(new string('0', 32 * 16)).Append(((ulong)_current.Pc).ToString("x16", CultureInfo.InvariantCulture)).Append(new string('x', 16));
                    return sb.Append("00000000").Append(new string('0', 32)).Append("xxxxxxxxxxxxxxxx").ToString();
            }

            if (p.StartsWith("Hg", StringComparison.Ordinal) || p.StartsWith("Hc", StringComparison.Ordinal))
            {
                return "OK";
            }

            if (p.StartsWith("Z0,", StringComparison.Ordinal) || p.StartsWith("z0,", StringComparison.Ordinal))
            {
                var addr = Convert.ToUInt32(p.Split(',')[1], 16);
                if (p[0] == 'Z')
                {
                    Armed.Add(addr);
                }
                else
                {
                    Armed.Remove(addr);
                    Removed.Add(addr);
                }

                return "OK";
            }

            if (p.StartsWith('m'))
            {
                var parts = p[1..].Split(',');
                var addr = Convert.ToUInt32(parts[0], 16);
                return Memory.TryGetValue(addr, out var bytes) ? Convert.ToHexString(bytes).ToLowerInvariant() : "E01";
            }

            return "";
        }

        private static string? Read(NetworkStream s)
        {
            int c;
            while ((c = s.ReadByte()) != '$')
            {
                if (c < 0)
                {
                    return null;
                }

                if (c == 0x03)
                {
                    return "\u0003";
                }
            }

            var sb = new StringBuilder();
            while ((c = s.ReadByte()) != '#')
            {
                if (c < 0)
                {
                    return null;
                }

                sb.Append((char)c);
            }

            s.ReadByte();
            s.ReadByte();
            return sb.ToString();
        }

        private void Send(NetworkStream s, string data)
        {
            var sum = data.Aggregate(0, (acc, ch) => (acc + ch) & 0xFF);
            var frame = Encoding.ASCII.GetBytes($"${data}#{sum:x2}");
            s.Write(frame);
            if (s.ReadByte() is not '+')
            {
                Dropped = true;
                throw new IOException("Wrong acknowledge character.");
            }
        }

        public void Dispose() => _listener.Stop();
    }
}
