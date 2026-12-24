using R3Config.Lang;

namespace R3Config.Svc;

// What a message box says about a failure. A refused write has a known reason,
// so it is told in the user's language; anything else keeps its own text.
public static class FaultText
{
    public static string Of(Exception fault)
    {
        ArgumentNullException.ThrowIfNull(fault);
        return fault is Rpcs3MutationBlockedException { Reason: MutBlock.Running or MutBlock.Locked } blocked
            ? UiText.GetText(blocked.Reason == MutBlock.Running ? "Msg.BlockedRpcs3" : "Msg.BlockedOtherR3Config")
            : fault.Message;
    }
}
