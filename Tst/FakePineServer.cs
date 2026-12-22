using System.Buffers.Binary;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using R3Config.PineHelper;

namespace R3Config.Tests;

// Local stand-in for the RPCS3 PINE server (pine_server.h at 0ca5eb0e):
// loopback only, synthetic guest memory, one client, scripted faults. It is
// the only PINE peer the helper is ever tested against.
internal sealed class FakePineServer : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly List<(uint Start, byte[] Bytes)> _regions = [];
    private readonly Task _loop;

    public FakePineServer()
    {
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _loop = Task.Run(ServeAsync);
    }

    public int Port { get; }

    public string Serial { get; set; } = "BLUS30001";

    public string AppVersion { get; set; } = "01.00";

    public string Uuid { get; set; } = "PPU-" + new string('a', 40);

    public string Title { get; set; } = "Synthetic Title";

    public string Version { get; set; } = "RPCS3 v0.0.0-fake";

    public PineEmuStatus Status { get; set; } = PineEmuStatus.Running;

    // Wire bytes of Read64 as the real server sends them (host little-endian).
    public bool BigEndianRead64 { get; set; }

    // Never answers anyone: another client already holds the single PINE slot.
    public bool Busy { get; set; }

    // Called with the 1-based batch number and its commands before the reply;
    // may change state, return replacement wire bytes, or Stall/Close.
    public Func<int, IReadOnlyList<byte>, FakePineAction>? Script { get; set; }

    public int Batches { get; private set; }

    public HashSet<byte> CommandsSeen { get; } = [];

    public void Map(uint start, byte[] bytes) => _regions.Add((start, bytes));

    public void Unmap(uint start) => _regions.RemoveAll(region => region.Start == start);

    // Idempotent: a test may stop the server before its scope ends.
    public async ValueTask DisposeAsync()
    {
        if (_stop.IsCancellationRequested)
        {
            return;
        }

        await _stop.CancelAsync();
        _listener.Stop();
        try
        {
            await _loop;
        }
        catch (Exception ex) when (ex is OperationCanceledException or SocketException or IOException or ObjectDisposedException)
        {
        }

        _stop.Dispose();
    }

    private async Task ServeAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            using var client = await _listener.AcceptTcpClientAsync(_stop.Token);
            await using var stream = client.GetStream();
            try
            {
                await ServeClientAsync(stream);
            }
            catch (Exception ex) when (ex is IOException or SocketException or EndOfStreamException)
            {
            }
        }
    }

    private async Task ServeClientAsync(NetworkStream stream)
    {
        var header = new byte[4];
        while (!_stop.IsCancellationRequested)
        {
            await stream.ReadExactlyAsync(header, _stop.Token);
            var total = BinaryPrimitives.ReadUInt32LittleEndian(header);
            var body = new byte[total - 4];
            await stream.ReadExactlyAsync(body, _stop.Token);
            if (Busy)
            {
                await Task.Delay(Timeout.Infinite, _stop.Token);
            }

            Batches++;
            var commands = Commands(body);
            CommandsSeen.UnionWith(commands);
            var action = Script?.Invoke(Batches, commands) ?? FakePineAction.Normal;
            switch (action.Kind)
            {
                case FakePineActionKind.Stall:
                    await Task.Delay(Timeout.Infinite, _stop.Token);
                    return;
                case FakePineActionKind.Close:
                    if (action.Bytes is not null)
                    {
                        await stream.WriteAsync(action.Bytes, _stop.Token);
                    }

                    return;
                case FakePineActionKind.Raw:
                    await stream.WriteAsync(action.Bytes!, _stop.Token);
                    continue;
                default:
                    await stream.WriteAsync(Reply(body), _stop.Token);
                    continue;
            }
        }
    }

    private static List<byte> Commands(byte[] body)
    {
        var commands = new List<byte>();
        var offset = 0;
        while (offset < body.Length)
        {
            var command = body[offset++];
            commands.Add(command);
            offset += command <= 0x03 ? 4 : command == 0x0F ? 4 : 0;
        }

        return commands;
    }

    private byte[] Reply(byte[] body)
    {
        var output = new List<byte> { 0, 0, 0, 0, 0 };
        var offset = 0;
        while (offset < body.Length)
        {
            var command = body[offset++];
            switch (command)
            {
                case <= 0x03:
                    var address = BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(offset));
                    offset += 4;
                    var width = 1 << command;
                    if (!TryRead(address, width, out var bytes))
                    {
                        return Fail();
                    }

                    // vm::read returns the guest big-endian value; ToArray writes it host-endian.
                    if (!BigEndianRead64 || width != 8)
                    {
                        Array.Reverse(bytes);
                    }

                    output.AddRange(bytes);
                    break;
                case 0x08:
                    AddString(output, Version);
                    break;
                case 0x0B:
                    AddString(output, Title);
                    break;
                case 0x0C:
                    AddString(output, Serial);
                    break;
                case 0x0D:
                    AddString(output, Uuid);
                    break;
                case 0x0E:
                    AddString(output, AppVersion);
                    break;
                case 0x0F:
                    var status = new byte[4];
                    BinaryPrimitives.WriteUInt32LittleEndian(status, (uint)Status);
                    output.AddRange(status);
                    offset += 4; // the real server's argument skip
                    break;
                default:
                    return Fail();
            }
        }

        var reply = output.ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(reply, (uint)reply.Length);
        return reply;
    }

    private bool TryRead(uint address, int width, out byte[] bytes)
    {
        bytes = new byte[width];
        foreach (var (start, data) in _regions)
        {
            if (address >= start && (ulong)address + (ulong)width <= (ulong)start + (ulong)data.Length)
            {
                Array.Copy(data, address - start, bytes, 0, width);
                return true;
            }
        }

        return false;
    }

    private static void AddString(List<byte> output, string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        var length = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(length, (uint)bytes.Length + 1);
        output.AddRange(length);
        output.AddRange(bytes);
        output.Add(0);
    }

    private static byte[] Fail() => [5, 0, 0, 0, 0xFF];
}

internal enum FakePineActionKind
{
    Normal,
    Raw,
    Stall,
    Close
}

internal sealed record FakePineAction(FakePineActionKind Kind, byte[]? Bytes = null)
{
    public static FakePineAction Normal { get; } = new(FakePineActionKind.Normal);
}
