using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;

namespace R3Config.PineHelper;

// --watch-session: one GDB connection for a whole boot, so that the game can
// run on between watches without reconnecting (RPCS3's stub has no detach and
// a client that leaves kills its thread, GDB.cpp read_char).
//
// stdin, one line each: a GdbWatchPlan as JSON starts a round; "cancel" stops
// the running round; "end" removes every breakpoint and ends the game with 'k'.
// End of input, or an error, never ends the user's game: the breakpoints go, the
// game runs on and the helper stays connected until RPCS3 closes the connection.
// stdout, one GdbSessionLine each: ready, progress, result, resumed, error,
// ended (no more rounds). Exit codes as for --write-watch.
public static class GdbWatchSessionHost
{
    private const int MaxLineChars = 1024 * 1024;

    public static async Task<int> RunAsync(TextReader input, TextWriter output)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(output);
        var lines = Channel.CreateUnbounded<string?>();
        _ = Task.Run(async () =>
        {
            try
            {
                while (await ReadBoundedLineAsync(input).ConfigureAwait(false) is { } line)
                {
                    await lines.Writer.WriteAsync(line).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is IOException or DecoderFallbackException or ObjectDisposedException)
            {
            }

            await lines.Writer.WriteAsync(null).ConfigureAwait(false);
        });

        // One read is outstanding at a time and outlives a round: a read started
        // while a round ran receives the line that comes after it.
        Task<string?>? pending = null;
        async Task<string?> NextLineAsync()
        {
            var line = await (pending ??= lines.Reader.ReadAsync().AsTask()).ConfigureAwait(false);
            pending = null;
            return line;
        }

        GdbWatchConnection? connection = null;
        var code = 0;
        var shutdown = false;
        try
        {
            while (true)
            {
                var line = await NextLineAsync().ConfigureAwait(false);
                if (line is null or "end")
                {
                    shutdown = line is not null;
                    break;
                }

                if (line == "cancel")
                {
                    continue;
                }

                var plan = Parse(line);
                if (plan is null)
                {
                    code = 1;
                    await WriteAsync(output, new GdbSessionLine("error", Error: "Invalid plan: one JSON line is required.", Code: 1)).ConfigureAwait(false);
                    break;
                }

                if (connection is null)
                {
                    connection = await GdbWatchConnection.OpenAsync(plan.Port, TimeSpan.FromSeconds(60), CancellationToken.None).ConfigureAwait(false);
                    await WriteAsync(output, new GdbSessionLine("ready")).ConfigureAwait(false);
                }

                using var cancel = new CancellationTokenSource();
                var round = connection.RoundAsync(plan, new SyncProgress(output), cancel.Token);
                var stop = false;
                while (!round.IsCompleted)
                {
                    pending ??= lines.Reader.ReadAsync().AsTask();
                    if (await Task.WhenAny(round, pending).ConfigureAwait(false) == pending)
                    {
                        var command = await NextLineAsync().ConfigureAwait(false);
                        if (command is null or "end" or "cancel")
                        {
                            stop |= command is not "cancel";
                            shutdown |= command is "end";
                            await cancel.CancelAsync().ConfigureAwait(false);
                        }
                        else
                        {
                            await WriteAsync(output, new GdbSessionLine("error", Error: "A round is running; the line was ignored.", Code: 0)).ConfigureAwait(false);
                        }
                    }
                }

                try
                {
                    var evidence = await round.ConfigureAwait(false);
                    await WriteAsync(output, new GdbSessionLine("result", Result: evidence)).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    await WriteAsync(output, new GdbSessionLine("error", Error: "Cancelled; no evidence is kept.", Code: 4)).ConfigureAwait(false);
                }
                catch (PineIdentityException ex)
                {
                    // Other code than analysed: no evidence, but the round cleaned
                    // up after itself and the connection still serves.
                    await Error(output, 2, ex.Message).ConfigureAwait(false);
                }

                if (stop || plan.End == "shutdown")
                {
                    shutdown |= plan.End == "shutdown";
                    break;
                }

                await connection.ResumeAsync(CancellationToken.None).ConfigureAwait(false);
                await WriteAsync(output, new GdbSessionLine("resumed")).ConfigureAwait(false);
            }
        }
        catch (PinePlanException ex)
        {
            code = await Error(output, 1, ex.Message).ConfigureAwait(false);
        }
        catch (PineIdentityException ex)
        {
            code = await Error(output, 2, ex.Message).ConfigureAwait(false);
        }
        catch (PineProtocolException ex)
        {
            code = await Error(output, 3, ex.Message).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is PineUnavailableException or IOException or SocketException)
        {
            code = await Error(output, 6, ex.Message).ConfigureAwait(false);
        }
        finally
        {
            if (shutdown && connection is not null)
            {
                await connection.ShutdownAsync().ConfigureAwait(false);
            }

            await WriteAsync(output, new GdbSessionLine("ended", Code: code)).ConfigureAwait(false);
            if (connection is not null)
            {
                await connection.ParkAsync().ConfigureAwait(false);
                await connection.DisposeAsync().ConfigureAwait(false);
            }
        }

        return code;
    }

    private static GdbWatchPlan? Parse(string line)
    {
        try
        {
            return JsonSerializer.Deserialize(line, GdbJson.Default.GdbWatchPlan);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static async Task<int> Error(TextWriter output, int code, string message)
    {
        await WriteAsync(output, new GdbSessionLine("error", Error: message, Code: code)).ConfigureAwait(false);
        return code;
    }

    private static readonly SemaphoreSlim Gate = new(1, 1);

    private static async Task WriteAsync(TextWriter output, GdbSessionLine line)
    {
        await Gate.WaitAsync().ConfigureAwait(false);
        try
        {
            await output.WriteLineAsync(JsonSerializer.Serialize(line, GdbJson.Default.GdbSessionLine)).ConfigureAwait(false);
            await output.FlushAsync().ConfigureAwait(false);
        }
        catch (IOException)
        {
        }
        finally
        {
            Gate.Release();
        }
    }

    private static async Task<string?> ReadBoundedLineAsync(TextReader reader)
    {
        var builder = new StringBuilder();
        var buffer = new char[1];
        while (await reader.ReadAsync(buffer).ConfigureAwait(false) == 1)
        {
            if (buffer[0] == '\n')
            {
                return builder.ToString().TrimEnd('\r');
            }

            if (builder.Length >= MaxLineChars)
            {
                return null;
            }

            builder.Append(buffer[0]);
        }

        return builder.Length == 0 ? null : builder.ToString();
    }

    // Progress written in order on the caller's thread (Progress<T> would post
    // to the thread pool and could reorder lines).
    private sealed class SyncProgress(TextWriter output) : IProgress<GdbWatchProgress>
    {
        public void Report(GdbWatchProgress value) => WriteAsync(output, new GdbSessionLine("progress", Progress: value)).GetAwaiter().GetResult();
    }
}
