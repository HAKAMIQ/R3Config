using R3Config.Svc;

namespace R3Config.PineHelper;

// The caller must sample the configured RPCS3 process and the same log reader
// immediately before and after the isolated helper runs. The wire protocol
// alone cannot distinguish two boots of the same executable.
public sealed record PineBootObservation(
    int ProcessId,
    DateTime ProcessStartedUtc,
    NclLiveSessionSnapshot Log);

public static class PineBootBinding
{
    public static bool IsSameBoot(PinePlan plan, PineBootObservation before, PineBootObservation after)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(after);

        return before.ProcessId > 0 &&
               before.ProcessId == after.ProcessId &&
               before.ProcessStartedUtc.Kind == DateTimeKind.Utc &&
               before.ProcessStartedUtc != default &&
               before.ProcessStartedUtc.Ticks == after.ProcessStartedUtc.Ticks &&
               after.ProcessStartedUtc.Kind == DateTimeKind.Utc &&
               before.Log.SessionId is not null &&
               before.Log.SessionId == after.Log.SessionId &&
               before.Log.Offset <= after.Log.Offset &&
               Matches(plan, before.Log) &&
               Matches(plan, after.Log);
    }

    private static bool Matches(PinePlan plan, NclLiveSessionSnapshot log) =>
        !log.SessionStopped &&
        log.State == NclLiveSessionState.Verified &&
        string.Equals(log.Serial, plan.Serial, StringComparison.Ordinal) &&
        PatVer.Equals(log.AppVersion, plan.AppVersion) &&
        log.PpuHashes.Count > 0 &&
        string.Equals("PPU-" + log.PpuHashes[0], plan.PpuHash, StringComparison.OrdinalIgnoreCase);
}
