using R3Config.Lang;
using R3Config.Svc;
using R3Config.Vm;

namespace R3Config.Tests;

// What the program answers when it does not know, or refuses.
internal static class PatchAnswerT
{
    public static void Run()
    {
        // Nothing is known before the analysis, so no page may say that the game has nothing.
        var beforeAnalysis = new PatPrev();
        beforeAnalysis.Clear();
        TestAssert.Assert(new[] { beforeAnalysis.OfclEmptyText, beforeAnalysis.CanEmptyText, beforeAnalysis.ChtEmptyText }.All(text => text == UiText.GetText("Patch.Empty")),
            "Expected every patch page to ask for the analysis before one ran.");
        beforeAnalysis.LoadErr("unreadable");
        TestAssert.Assert(beforeAnalysis.ChtEmptyText == beforeAnalysis.EmptyTxt && beforeAnalysis.ChtEmptyText != UiText.GetText("Patch.Empty.Artemis.None"),
            "Expected an unreadable patch file to be named, not reported as a game without codes.");

        // A refused write is told in the user's language, not with the English text of the exception.
        TestAssert.Assert(FaultText.Of(new Rpcs3MutationBlockedException(MutBlock.Running, "English")) == UiText.GetText("Msg.BlockedRpcs3") &&
               FaultText.Of(new Rpcs3MutationBlockedException(MutBlock.Locked, "English")) == UiText.GetText("Msg.BlockedOtherR3Config") &&
               FaultText.Of(new InvalidOperationException("own text")) == "own text",
            "Expected a refused write to be explained in the user's language.");
    }
}
