using System.IO;
using System.Windows.Automation;

namespace R3Config.Tests;

// Documentation screenshots of the real window, for the public explainer and
// the Wiki. The interactive run already brings every surface into the state a
// reader is shown, so the pictures are taken from that run instead of from a
// second harness that would have to reproduce it.
//
// Nothing is captured unless R3_DOC_SHOTS names a folder, so the release gate
// behaves exactly as before. R3_UI_SHOTS stays what it was: narrow renders for
// test evidence. This one writes whole windows for publication.
public static partial class OutOfProcessUiT
{
    // Composition settles a frame or two after a tab is selected; without the
    // pause the picture can catch a half-drawn panel.
    private static void DocShot(
        IntPtr window,
        string language,
        string name)
    {
        var folder = Environment.GetEnvironmentVariable("R3_DOC_SHOTS");
        if (string.IsNullOrWhiteSpace(folder))
        {
            return;
        }

        Thread.Sleep(600);
        var tag = language.StartsWith("ar", StringComparison.OrdinalIgnoreCase) ? "ar" : "en";
        WindowCapture.SavePng(window, Path.Combine(folder, $"{name}-{tag}.png"));
    }

    private static bool DocShotsWanted =>
        !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("R3_DOC_SHOTS"));

    // The two surfaces the interactive run has no reason to open: the runtime
    // tab, and the Advanced window behind the "More" button. They are visited
    // only while screenshots are being taken, so the gated workflow is not
    // given extra steps it does not need.
    private static void DocShotExtras(
        System.Diagnostics.Process process,
        string language)
    {
        if (!DocShotsWanted)
        {
            return;
        }

        var window = process.MainWindowHandle;
        var main = AutomationElement.FromHandle(window);
        Select(Find(main, "Runtime.Tab", 10));
        DocShot(window, language, "07-runtime");

        // The More button carries no AutomationId, so it is found by the name
        // the current language gives it.
        var more = FindText(AutomationElement.FromHandle(window), UiTextFor(language, "Action.More"), 5);
        if (more is null)
        {
            throw new InvalidOperationException("The Advanced tools button was not found for the documentation shot.");
        }

        Invoke(more);
        var advanced = WaitFor(
            () => TopLevelOf(process.Id, window),
            10,
            "Advanced tools window");
        var advancedHandle = new IntPtr(advanced.Current.NativeWindowHandle);
        WindowCapture.Foreground(advancedHandle, process.Id);
        DocShot(advancedHandle, language, "08-advanced");

        // Recovery is the section the explainer shows: the run has written
        // settings and a patch by now, so its list holds the real snapshots
        // those writes produced.
        var recovery = FindText(advanced, UiTextFor(language, "Adv.Recovery"), 5)
            ?? throw new InvalidOperationException("The Recovery section was not found in the Advanced tools window.");
        if (recovery.TryGetCurrentPattern(SelectionItemPattern.Pattern, out _))
        {
            Select(recovery);
        }
        else
        {
            Invoke(recovery);
        }

        DocShot(advancedHandle, language, "10-recovery");
        if (!advanced.TryGetCurrentPattern(WindowPattern.Pattern, out var pattern))
        {
            throw new InvalidOperationException("The Advanced tools window cannot be closed through its window pattern.");
        }

        ((WindowPattern)pattern).Close();

        WaitFor(
            () => AutomationElement.FromHandle(window) is { Current.IsEnabled: true } ready && !HasDialog(process.Id) ? ready : null,
            10,
            "main window after the Advanced tools window closed");
    }

    // "Advanced tools" is both the button's label and the window's title, so a
    // text match would find the main window as well. The window is identified
    // by not being the main one instead.
    private static AutomationElement? TopLevelOf(
        int processId,
        IntPtr mainWindow)
    {
        foreach (AutomationElement element in AutomationElement.RootElement.FindAll(
            TreeScope.Subtree,
            new AndCondition(
                new PropertyCondition(AutomationElement.ProcessIdProperty, processId),
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Window))))
        {
            if (element.Current.NativeWindowHandle != (int)mainWindow && !element.Current.IsOffscreen)
            {
                return element;
            }
        }

        return null;
    }

    private static string UiTextFor(
        string language,
        string key)
    {
        var previous = R3Config.Lang.UiText.CurLang;
        try
        {
            R3Config.Lang.UiText.SetLang(language);
            return R3Config.Lang.UiText.GetText(key);
        }
        finally
        {
            R3Config.Lang.UiText.SetLang(previous);
        }
    }
}
