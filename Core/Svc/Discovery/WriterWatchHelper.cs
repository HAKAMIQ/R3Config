using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace R3Config.Svc.Discovery;

public enum WriterWatchError
{
    Unavailable,
    IdentityMismatch,
    ProtocolFailed
}

public sealed class WriterWatchException(WriterWatchError error, string message, Exception? inner = null) : Exception(message, inner)
{
    public WriterWatchError Error { get; } = error;
}

// The value and the stores to arm for it, while the game runs for Seconds.
public sealed record WriterWatchPlan(uint Target, int Width, IReadOnlyList<PpuStoreCandidate> Candidates, int Seconds);

public sealed record WriterWatchProgress(int Stops, int Armed, int TargetWrites, double Seconds, int Planned);

public sealed record WriterWatchReport(PpuWatchResult Result, double Seconds, ulong? ValueBefore, ulong? ValueAfter);

// Runs one watch round after another on one boot of the game.
public interface IWriterWatch : IDisposable
{
    Task<WriterWatchReport> RunAsync(WriterWatchPlan plan, IProgress<WriterWatchProgress>? progress, CancellationToken cancellationToken);
}

// The read-only helper's --watch-session (R3-W). One helper serves one boot:
// RPCS3's GDB server accepts a single connection for the life of a game, so the
// helper is started by the first round and kept. Disposing closes its input
// only. It then removes its breakpoints, lets the game run on and ends by itself
// with the emulator; killing it would cost the user a processor core
// (GDB.cpp wait_with_interrupts spins on a closed connection).
public sealed class WriterWatchHelper : IWriterWatch
{
    // Connecting, reading every armed word and cleaning up, besides the round.
    private static readonly TimeSpan Overhead = TimeSpan.FromSeconds(90);
    private readonly string _helperPath;
    private readonly int _port;
    private Process? _process;
    private bool _ended;

    public WriterWatchHelper(string helperPath, int port)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(helperPath);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(port);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(port, 65535);
        _helperPath = Path.GetFullPath(helperPath);
        _port = port;
    }

    public async Task<WriterWatchReport> RunAsync(WriterWatchPlan plan, IProgress<WriterWatchProgress>? progress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(plan);
        cancellationToken.ThrowIfCancellationRequested();
        if (_ended)
        {
            throw new WriterWatchException(WriterWatchError.Unavailable, "The watch session of this boot has ended.");
        }

        var process = _process ??= Start();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(plan.Seconds) + Overhead);
        try
        {
            var line = JsonSerializer.Serialize(
                new WriterWatchWirePlan(_port, plan.Target, plan.Width, [.. plan.Candidates.Select(c => new WriterWatchWireCandidate(c.Address, c.Word))], plan.Seconds, "resume"),
                WriterWatchJson.Default.WriterWatchWirePlan);
            await process.StandardInput.WriteLineAsync(line.AsMemory(), limit.Token).ConfigureAwait(false);
            await process.StandardInput.FlushAsync(limit.Token).ConfigureAwait(false);
            // The helper answers a cancel after it cleaned up and resumed the game.
            await using var cancel = cancellationToken.Register(() => Send(process, "cancel"));
            return await ReadRoundAsync(process.StandardOutput, progress, limit.Token, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
            _ended = true;
            throw new WriterWatchException(WriterWatchError.ProtocolFailed, "The watch helper broke off.", ex);
        }
        catch (OperationCanceledException ex) when (limit.IsCancellationRequested)
        {
            _ended = true;
            throw new WriterWatchException(WriterWatchError.Unavailable, "The watch helper did not finish in time.", ex);
        }
    }

    private async Task<WriterWatchReport> ReadRoundAsync(
        StreamReader reader, IProgress<WriterWatchProgress>? progress, CancellationToken limit, CancellationToken cancellationToken)
    {
        WriterWatchWireResult? result = null;
        WriterWatchWireLine? error = null;
        while (true)
        {
            var text = await reader.ReadLineAsync(limit).ConfigureAwait(false);
            var line = text is null ? null : JsonSerializer.Deserialize(text, WriterWatchJson.Default.WriterWatchWireLine);
            switch (line?.Kind)
            {
                case "progress":
                    if (line.Progress is { } step)
                    {
                        progress?.Report(step);
                    }

                    continue;
                case "result":
                    result = line.Result;
                    continue;
                case "error":
                    error = line;
                    continue;
                case "ready":
                    continue;
                case "resumed":
                    break;
                default:
                    // "ended", an unknown line or the end of the output.
                    _ended = true;
                    break;
            }

            if (error is { Code: 4 })
            {
                cancellationToken.ThrowIfCancellationRequested();
            }

            if (error is not null || result is null)
            {
                throw new WriterWatchException(
                    error?.Code switch
                    {
                        2 => WriterWatchError.IdentityMismatch,
                        6 => WriterWatchError.Unavailable,
                        _ => WriterWatchError.ProtocolFailed
                    },
                    error?.Error ?? "The watch helper ended without a result.");
            }

            return new WriterWatchReport(
                new PpuWatchResult(result.Verdict, result.Writers, result.Others, result.Stops, result.Unexplained),
                result.Seconds, result.ValueBefore, result.ValueAfter);
        }
    }

    private Process Start()
    {
        var start = new ProcessStartInfo(_helperPath)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = Encoding.UTF8,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        start.ArgumentList.Add("--watch-session");
        try
        {
            return Process.Start(start) ?? throw new InvalidOperationException("The helper did not start.");
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            throw new WriterWatchException(WriterWatchError.Unavailable, "The watch helper could not be started.", ex);
        }
    }

    private static void Send(Process process, string line)
    {
        try
        {
            process.StandardInput.WriteLine(line);
            process.StandardInput.Flush();
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            // The helper is gone; reading its output says so.
        }
    }

    public void Dispose()
    {
        _ended = true;
        if (_process is not { } process)
        {
            return;
        }

        _process = null;
        try
        {
            process.StandardInput.Close();
        }
        catch (IOException)
        {
            // It already left.
        }

        process.Dispose();
    }
}

// The lines of --watch-session, one JSON object each (GdbWatchSessionHost).
internal sealed record WriterWatchWireCandidate(uint Address, uint Word);

internal sealed record WriterWatchWirePlan(int Port, uint Target, int Width, IReadOnlyList<WriterWatchWireCandidate> Candidates, int Seconds, string End);

internal sealed record WriterWatchWireResult(
    PpuWriteVerdict Verdict,
    IReadOnlyList<PpuWriterEvidence> Writers,
    IReadOnlyList<PpuWriterEvidence> Others,
    int Stops,
    double Seconds,
    PpuUnexplainedChanges? Unexplained = null,
    ulong? ValueBefore = null,
    ulong? ValueAfter = null);

internal sealed record WriterWatchWireLine(string Kind, WriterWatchWireResult? Result = null, WriterWatchProgress? Progress = null, string? Error = null, int Code = 0);

[JsonSourceGenerationOptions(UseStringEnumConverter = true)]
[JsonSerializable(typeof(WriterWatchWirePlan))]
[JsonSerializable(typeof(WriterWatchWireLine))]
internal sealed partial class WriterWatchJson : JsonSerializerContext;
