using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace R3Config.Svc.Discovery;

// Runs the separate read-only PINE helper for one snapshot. The caller names
// its executable; nothing here looks for one, starts one by itself or knows
// the PINE protocol. The process never outlives the call.
public sealed class GuestSnapshotHelper : IGuestSnapshotReader
{
    private const int MaxErrorChars = 4096;
    private static readonly TimeSpan ExitGrace = TimeSpan.FromSeconds(2);
    private readonly string _helperPath;
    private readonly int _port;
    private readonly GuestBatchMemory _memory = new();

    public GuestSnapshotHelper(string helperPath, int port)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(helperPath);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(port);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(port, 65535);
        _helperPath = Path.GetFullPath(helperPath);
        _port = port;
    }

    public async Task<GuestSnapshotData> ReadAsync(
        GuestSnapshotRequest request, bool synthetic, CancellationToken cancellationToken)
    {
        GuestSnapshotRules.Validate(request);
        cancellationToken.ThrowIfCancellationRequested();
        using var process = Start();
        try
        {
            var errors = ErrorsAsync(process.StandardError);
            var plan = GuestSnapshotWire.WritePlan(new GuestSnapshotPlan(_port, request, synthetic));
            await process.StandardInput.WriteLineAsync(plan.AsMemory(), cancellationToken).ConfigureAwait(false);
            await process.StandardInput.FlushAsync(cancellationToken).ConfigureAwait(false);
            GuestSnapshotData? data = null;
            GuestSnapshotException? broken = null;
            try
            {
                data = await GuestSnapshotWire.ReadAsync(process.StandardOutput.BaseStream, _memory, cancellationToken).ConfigureAwait(false);
            }
            catch (GuestSnapshotException ex) when (ex.Error == GuestSnapshotError.ProtocolFailed)
            {
                // A failed helper sends no snapshot; its exit code names why.
                broken = ex;
            }

            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            if (process.ExitCode != 0)
            {
                throw new GuestSnapshotException(Reason(process.ExitCode), await errors.ConfigureAwait(false), broken);
            }

            return data ?? throw broken!;
        }
        catch (IOException ex)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new GuestSnapshotException(GuestSnapshotError.ProtocolFailed, "The helper closed its pipe early.", ex);
        }
        finally
        {
            await StopAsync(process).ConfigureAwait(false);
        }
    }

    private Process Start()
    {
        var start = new ProcessStartInfo(_helperPath)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = Encoding.UTF8,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        start.ArgumentList.Add("--snapshot");
        try
        {
            return Process.Start(start) ?? throw new InvalidOperationException("The helper did not start.");
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            throw new GuestSnapshotException(GuestSnapshotError.Unavailable, "The PINE helper could not be started.", ex);
        }
    }

    private static GuestSnapshotError Reason(int exitCode) => exitCode switch
    {
        1 => GuestSnapshotError.InvalidRequest,
        2 => GuestSnapshotError.IdentityMismatch,
        5 => GuestSnapshotError.LimitExceeded,
        6 => GuestSnapshotError.Unavailable,
        _ => GuestSnapshotError.ProtocolFailed
    };

    // Reads to the end so the helper never blocks on a full pipe.
    private static async Task<string> ErrorsAsync(StreamReader reader)
    {
        var kept = new StringBuilder();
        var buffer = new char[512];
        try
        {
            int count;
            while ((count = await reader.ReadAsync(buffer).ConfigureAwait(false)) > 0)
            {
                kept.Append(buffer, 0, Math.Min(count, MaxErrorChars - kept.Length));
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            kept.Append(" (error text cut short)");
        }

        return kept.ToString().Trim();
    }

    // Closing stdin asks the helper to cancel; after the grace period its
    // process is ended. Only the process started above is touched.
    private static async Task StopAsync(Process process)
    {
        try
        {
            process.StandardInput.Close();
        }
        catch (IOException)
        {
            // The helper already left; the wait below confirms it.
        }

        using var grace = new CancellationTokenSource(ExitGrace);
        try
        {
            await process.WaitForExitAsync(grace.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            process.Kill();
            await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
        }
    }
}
