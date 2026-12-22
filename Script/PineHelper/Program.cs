using System.Text;
using System.Text.Json;
using R3Config.PineHelper;
using R3Config.Svc.Discovery;

// Child-process contract (PINE-HELPER-CONTRACT.md section 1): one plan JSON
// line on stdin, one evidence JSON on stdout. With --snapshot the plan and the
// result are those of GuestSnapshotWire. Closing stdin cancels. Exit
// codes: 0 ok, 1 invalid plan, 2 identity mismatch, 3 protocol error,
// 4 cancelled, 5 limit reached, 6 server unavailable. Anything but 0 means
// "no evidence"; nothing is written anywhere else.
const int MaxPlanChars = 1024 * 1024;
var snapshot = args is ["--snapshot"];
var writeWatch = args is ["--write-watch"];
if (args is ["--watch-session"])
{
    // R3-W session: plan lines in, progress and result lines out, one GDB
    // connection for the whole boot (GdbWatchSessionHost).
    return await GdbWatchSessionHost.RunAsync(Console.In, Console.Out).ConfigureAwait(false);
}

if (args.Length != 0 && !snapshot && !writeWatch)
{
    return await Fail(1, "Unknown arguments.").ConfigureAwait(false);
}

var limits = new PineLimits();
using var cancel = new CancellationTokenSource();
Console.CancelKeyPress += (_, args) =>
{
    args.Cancel = true;
    cancel.Cancel();
};

var stdin = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false, true));
string? line;
try
{
    line = await ReadBoundedLineAsync(stdin, MaxPlanChars).ConfigureAwait(false);
}
catch (DecoderFallbackException)
{
    line = null;
}

PinePlan? plan = null;
GdbWatchPlan? watchPlan = null;
var snapshotPlan = snapshot ? GuestSnapshotWire.ReadPlan(line) : null;
try
{
    plan = line is null || snapshot || writeWatch ? null : JsonSerializer.Deserialize(line, PineJson.Default.PinePlan);
    watchPlan = line is null || !writeWatch ? null : JsonSerializer.Deserialize(line, GdbJson.Default.GdbWatchPlan);
}
catch (JsonException)
{
}

if (plan is null && snapshotPlan is null && watchPlan is null)
{
    await Console.Error.WriteLineAsync("Invalid plan: one JSON line is required on stdin.").ConfigureAwait(false);
    return 1;
}

// Closing stdin (or EOF after the plan) is the parent's cancel signal.
_ = Task.Run(async () =>
{
    var buffer = new char[256];
    while (await stdin.ReadAsync(buffer).ConfigureAwait(false) > 0)
    {
    }

    await cancel.CancelAsync().ConfigureAwait(false);
});

try
{
    if (watchPlan is not null)
    {
        // Execution breakpoints on the stores R3-C found (RPCS3 PPU interpreter + GDB stub).
        var watched = await GdbWatchSession.RunAsync(watchPlan, cancel.Token).ConfigureAwait(false);
        await Console.Out.WriteLineAsync(JsonSerializer.Serialize(watched, GdbJson.Default.GdbWatchEvidence)).ConfigureAwait(false);
        return 0;
    }

    if (snapshotPlan is not null)
    {
        var data = await PineSession.SnapshotAsync(snapshotPlan, limits, cancel.Token).ConfigureAwait(false);
        cancel.Token.ThrowIfCancellationRequested();
        await using var output = Console.OpenStandardOutput();
        await GuestSnapshotWire.WriteAsync(output, data, cancel.Token).ConfigureAwait(false);
        return 0;
    }

    var evidence = await PineSession.CollectAsync(plan!, limits, cancel.Token).ConfigureAwait(false);
    var json = JsonSerializer.Serialize(evidence, PineJson.Default.PineEvidence);
    if (Encoding.UTF8.GetByteCount(json) > limits.MaxEvidenceBytes)
    {
        await Console.Error.WriteLineAsync("Evidence exceeds its size limit; nothing is kept.").ConfigureAwait(false);
        return 5;
    }

    // A cancel that arrived after collection still withholds the evidence.
    cancel.Token.ThrowIfCancellationRequested();
    await Console.Out.WriteLineAsync(json).ConfigureAwait(false);
    return 0;
}
catch (PinePlanException ex)
{
    return await Fail(1, ex.Message).ConfigureAwait(false);
}
catch (PineIdentityException ex)
{
    return await Fail(2, ex.Message).ConfigureAwait(false);
}
catch (PineProtocolException ex)
{
    return await Fail(3, ex.Message).ConfigureAwait(false);
}
catch (OperationCanceledException)
{
    return await Fail(4, "Cancelled; no evidence is kept.").ConfigureAwait(false);
}
catch (PineLimitException ex)
{
    return await Fail(5, ex.Message).ConfigureAwait(false);
}
catch (IOException)
{
    return await Fail(4, "The caller closed its pipe; nothing is kept.").ConfigureAwait(false);
}
catch (PineUnavailableException ex)
{
    return await Fail(6, ex.Message).ConfigureAwait(false);
}

static async Task<int> Fail(int code, string message)
{
    await Console.Error.WriteLineAsync(message).ConfigureAwait(false);
    return code;
}

static async Task<string?> ReadBoundedLineAsync(StreamReader reader, int maxChars)
{
    var builder = new StringBuilder();
    var buffer = new char[1];
    while (await reader.ReadAsync(buffer).ConfigureAwait(false) == 1)
    {
        if (buffer[0] == '\n')
        {
            return builder.ToString().TrimEnd('\r');
        }

        if (builder.Length >= maxChars)
        {
            return null;
        }

        builder.Append(buffer[0]);
    }

    return builder.Length == 0 ? null : builder.ToString();
}
