using System.Diagnostics;

namespace R3Config.Tests;

// The rule every real key press of the UI tests depends on. Nothing here sends
// a key or moves a window: only the decision is tested.
internal static class WindowInputT
{
    public static void Run()
    {
        // The desktop window always exists and is never ours.
        var foreign = WindowCapture.DesktopShell();
        foreach (var (window, what) in new[]
                 {
                     (IntPtr.Zero, "No window"),
                     (foreign, "A window of another process"),
                     (new IntPtr(0x7FFF_FFF0), "A window that does not exist")
                 })
        {
            TestAssert.Assert(!WindowCapture.BelongsTo(window, Environment.ProcessId) && !WindowCapture.IsInFront(window, Environment.ProcessId),
                what + " must not receive keys.");
            TestAssert.Assert(!WindowCapture.TryForegroundOwn(window), what + " is not brought to the front.");
        }

        if (foreign != IntPtr.Zero)
        {
            var owners = Process.GetProcesses().Where(process => WindowCapture.BelongsTo(foreign, process.Id)).ToArray();
            TestAssert.Assert(owners.Length == 1 && owners[0].Id != Environment.ProcessId, "A window belongs to exactly one process.");
        }

        Console.WriteLine("UI input PASS: only a verified window of the verified process can receive keys.");
    }
}
