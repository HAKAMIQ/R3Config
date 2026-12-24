using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using R3Config.Lang;
using R3Config.Svc.Discovery;
using R3Config.View;
using R3Config.Vm;

namespace R3Config.Tests;

// The Debug discovery window, rendered in both languages and driven through
// its own controls on the offline practice game.
internal static class CheatDiscoveryUiT
{
    public static void VerifyRuntime(string language, bool isDark, string? shotDirectory)
    {
        var dialog = new CheatDiscoveryDlg(owner: null, new CheatDiscoveryVm()) { ShowActivated = false };
        dialog.Show();
        try
        {
            Drain(dialog.Dispatcher);
            var vm = (CheatDiscoveryVm)dialog.DataContext;
            var rtl = UiText.IsRtl;
            Check(dialog.FlowDirection == (rtl ? FlowDirection.RightToLeft : FlowDirection.LeftToRight), language + ": window direction");
            var advanced = Find<Expander>(dialog, "Advanced");
            Check(!advanced.IsExpanded, language + ": technical details start closed.");
            // The check while playing froze a real game, so this version shows no way to it.
            Check(!CheatDiscoveryVm.WatchOffered && !vm.ForWatch &&
                  !Descendants<FrameworkElement>(dialog).Any(item => AutomationProperties.GetAutomationId(item) is "Discovery.ForWatch" or "Discovery.VerifyWriter"),
                language + ": the check while playing is not offered.");
            Shoot("simple");
            advanced.IsExpanded = true;
            Drain(dialog.Dispatcher);
            Check(Find<Button>(dialog, "First").IsEnabled && !Find<Button>(dialog, "Next").IsEnabled &&
                  !Find<Button>(dialog, "Cancel").IsEnabled && !Find<Button>(dialog, "FindPointers").IsEnabled,
                language + ": only a first scan is offered at the start.");

            var goal = Find<ComboBox>(dialog, "Goal");
            goal.SelectedItem = vm.Goals.Single(item => item.Goal == DiscoveryGoal.Health);
            Drain(dialog.Dispatcher);
            Check(Find<TextBlock>(dialog, "GoalHint").Text == vm.GoalHint && !Find<TextBox>(dialog, "Operand").IsVisible, language + ": health starts without a number.");
            advanced.IsExpanded = false;
            Shoot("goal");
            advanced.IsExpanded = true;
            goal.SelectedIndex = 0;
            Drain(dialog.Dispatcher);

            Find<TextBox>(dialog, "Operand").Text = "30";
            Select(dialog, vm, MemoryScanKind.Exact);
            Press(dialog, vm, "First");
            Select(dialog, vm, MemoryScanKind.Decreased);
            Press(dialog, vm, "Next");
            Select(dialog, vm, MemoryScanKind.Unchanged);
            Press(dialog, vm, "Next");
            Select(dialog, vm, MemoryScanKind.Decreased);
            Press(dialog, vm, "Next");
            Press(dialog, vm, "FindPointers");

            var candidates = Find<ListBox>(dialog, "Candidates");
            var pointers = Find<ListBox>(dialog, "Pointers");
            Check(candidates.Items.Count == 1 && candidates.SelectedItem is not null && pointers.Items.Count == 1,
                $"{language}: the window isolates one value and its pointer ({candidates.Items.Count}, {pointers.Items.Count}).");
            Check(Find<ListBox>(dialog, "Instructions").Items.Count == 0 && !Find<Button>(dialog, "Analyze").IsEnabled,
                language + ": without the game's code nothing is analysed.");
            pointers.SelectedIndex = 0;
            Drain(dialog.Dispatcher);
            Check(Find<TextBox>(dialog, "Export").Text.Contains("RuntimeExecutionRequired", StringComparison.Ordinal),
                language + ": the preview follows the selected pointer.");
            Check(Find<TextBox>(dialog, "Session").Text.StartsWith("TEST00000", StringComparison.Ordinal), language + ": session identity");
            foreach (var technical in new FrameworkElement[]
                     {
                         candidates, pointers, Find<TextBox>(dialog, "Session"), Find<TextBox>(dialog, "Export"), Find<TextBox>(dialog, "Operand")
                     })
            {
                Check(technical.FlowDirection == FlowDirection.LeftToRight, $"{language}: technical text stays left to right ({technical}).");
            }

            foreach (var list in new[] { candidates, pointers })
            {
                var row = Descendants<TextBlock>(list).Single(text => text.Text.Length > 0);
                Check(row.Text.StartsWith("0x", StringComparison.Ordinal) && row.FlowDirection == FlowDirection.LeftToRight,
                    $"{language}: a technical row must read left to right: {row.Text} ({row.FlowDirection}).");
            }

            var content = (FrameworkElement)dialog.Content;
            var texts = Descendants<TextBlock>(content).Where(text => text.IsVisible && text.Text.Length > 0).ToArray();
            // What the search did stays on screen; what it cannot reach moved
            // behind the circled "i" on the step's title on 2026-12-24. Unlike
            // the expander it replaced, its body is built while it is closed, so
            // the text is reachable by a screen reader and by this test without
            // opening anything; the press below proves the button itself works.
            var help = Find<Button>(dialog, "Help.Info");
            var helpBody = Find<StackPanel>(dialog, "Help");
            Check(!helpBody.IsVisible, language + ": the explanation is closed until it is asked for.");
            Click(help);
            Drain(dialog.Dispatcher);
            Check(helpBody.IsVisible, language + ": the circled i opens the explanation.");
            var folded = Descendants<TextBlock>(content).Where(text => text.Text.Length > 0).ToArray();
            Check(texts.Any(text => text.Text == vm.Status), language + ": the status line is shown.");
            Check(texts.Any(text => text.Text == vm.SnapshotStatus), language + ": the snapshot line is shown.");
            Check(texts.Any(text => text.Text == vm.EvidenceDetail), language + ": the evidence detail is shown.");
            Check(vm.Coverage.Length > 0 && texts.Any(text => text.Text == vm.Coverage), language + ": how far the scan reached is shown.");
            Check(folded.Any(text => text.Text == vm.Excluded), language + ": what the scan cannot reach is in the window.");
            Check(folded.All(text => !text.Text.Contains("Discovery.", StringComparison.Ordinal)), language + ": every text is translated.");
            Click(help);
            Drain(dialog.Dispatcher);
            Check(!helpBody.IsVisible, language + ": pressing the circled i again closes it.");
            Check(texts.All(text => text.ActualWidth <= content.ActualWidth), language + ": no text is wider than the window.");

            WindowA11y.Look(dialog);
            var order = WindowA11y.OutOfOrder(content);
            Check(order.Count == 0, $"{language}: the Tab key follows the reading order: {string.Join(" ", order)}");

            ((ScrollViewer)content).ScrollToTop();
            Shoot("top");
            ((ScrollViewer)content).ScrollToBottom();
            Shoot("bottom");
            advanced.IsExpanded = false;
            ((ScrollViewer)content).ScrollToTop();
            Shoot("result");

            void Shoot(string part)
            {
                if (!string.IsNullOrWhiteSpace(shotDirectory))
                {
                    Drain(dialog.Dispatcher);
                    Directory.CreateDirectory(shotDirectory);
                    Shot((FrameworkElement)dialog.Content, dialog.Background, rtl, Path.Combine(
                        shotDirectory, $"{(isDark ? "dark" : "light")}-{language}-CheatDiscovery-{part}.png"));
                }
            }
        }
        finally
        {
            dialog.Close();
            Drain(dialog.Dispatcher);
        }

        Analysis(language, isDark, shotDirectory);
        Goals(language);
        Launcher(language, isDark, shotDirectory);
        Console.WriteLine($"CheatDiscoveryUi {language} dark={isDark} PASS");
    }

    // Starting a synthetic game through the window's own controls.
    private static void Launcher(string language, bool isDark, string? shotDirectory)
    {
        var root = Path.Combine(Path.GetTempPath(), "R3DiscoveryUi-" + Guid.NewGuid().ToString("N"));
        var world = new DiscoveryLaunchT.World(root);
        var dialog = new CheatDiscoveryDlg(owner: null, world.Vm) { ShowActivated = false };
        try
        {
            dialog.Show();
            Stage(DiscoveryGameState.Choose, "choose");
            var games = Find<ComboBox>(dialog, "Game");
            Check(games.Items.Count == 2 && games.IsEnabled && games.SelectedItem == (object?)world.Vm.SelectedGame && Find<Button>(dialog, "Launch").IsVisible,
                language + ": the games of the main window are offered.");
            Check(Descendants<TextBlock>(games).Any(text => text.Text == world.Vm.SelectedGame?.Label && text.FlowDirection == FlowDirection.LeftToRight),
                language + ": a game name reads left to right, so its bracket stays at the end.");
            games.SelectedIndex = 1;
            Drain(dialog.Dispatcher);
            Check(world.Selected?.Serial == DiscoveryLaunchT.Second, language + ": the chosen game is selected.");
            for (var item = 0; item < world.List.Count; item++)
            {
                // A reloaded library brings new entries for the same games.
                world.List[item] = DiscoveryLaunchT.World.Game(world.List[item].Serial);
            }

            world.Selected = world.List[1];
            Stage(DiscoveryGameState.Choose, "reloaded");
            Check(games.SelectedIndex == 1 && Equals(games.SelectionBoxItem, world.Vm.SelectedGame), $"{language}: the chosen game stays shown after a reload: '{games.SelectionBoxItem}' ({games.SelectedIndex}).");
            games.SelectedIndex = 0;
            WindowA11y.Look(dialog);
            Press(dialog, world.Vm, "Launch");
            Check(world.Launches.SequenceEqual([DiscoveryLaunchT.Wanted]) && !Find<Button>(dialog, "Launch").IsEnabled && !games.IsEnabled,
                language + ": one press starts one game.");
            world.Start(DiscoveryLaunchT.Emulator);
            world.Log(string.Empty);
            Stage(DiscoveryGameState.Loading, "loading");
            world.Log(DiscoveryLaunchT.Boot(DiscoveryLaunchT.Wanted));
            world.Listening = true;
            Stage(DiscoveryGameState.Running, "running");
            Check(!System.Text.RegularExpressions.Regex.IsMatch(world.Vm.GameStatus, @"\w+, \d"), $"{language}: serial and version are not two neighbouring left-to-right words: {world.Vm.GameStatus}");
            Check(Find<Button>(dialog, "Connect") is { IsVisible: true, IsEnabled: true } && !world.Vm.Connected, language + ": the connection waits for the user.");
            Press(dialog, world.Vm, "Connect");
            Check(world.Vm.Connected && Find<Button>(dialog, "First").IsEnabled, language + ": connected after consent.");
            // The launcher used to vanish once a game was seen, which read as
            // "this window cannot start a game" (owner, 2026-12-23). It now
            // stays, disabled, and says why.
            Check(Find<Button>(dialog, "Launch") is { IsVisible: true, IsEnabled: false },
                language + ": the launcher stays on screen, disabled, after connecting.");
            var why = Find<TextBlock>(dialog, "LaunchHint");
            Check(why.IsVisible && why.Text.Length > 0 && why.Text == world.Vm.LaunchHint,
                $"{language}: the launcher says why it is off: '{why.Text}'.");
        }
        finally
        {
            dialog.Close();
            Drain(dialog.Dispatcher);
            Directory.Delete(root, true);
        }

        void Stage(DiscoveryGameState state, string part)
        {
            // The window observes by itself too; a running observation skips this one.
            var clock = System.Diagnostics.Stopwatch.StartNew();
            do
            {
                NclEvidenceDialogT.Pump(dialog.Dispatcher, world.Vm.ObserveAsync());
                Drain(dialog.Dispatcher);
            }
            while (world.Vm.GameState != state && clock.Elapsed < TimeSpan.FromSeconds(10));

            var status = Find<TextBlock>(dialog, "GameStatus");
            Check(world.Vm.GameState == state && status.IsVisible && status.Text == world.Vm.GameStatus && status.Text.Length > 0 &&
                  AutomationProperties.GetLiveSetting(status) == AutomationLiveSetting.Polite, $"{language}: the window shows {state}: {world.Vm.GameState}, {status.Text}");
            if (!string.IsNullOrWhiteSpace(shotDirectory))
            {
                Directory.CreateDirectory(shotDirectory);
                Shot((FrameworkElement)dialog.Content, dialog.Background, UiText.IsRtl, Path.Combine(
                    shotDirectory, $"{(isDark ? "dark" : "light")}-{language}-CheatDiscovery-launch-{part}.png"));
            }
        }
    }

    // From one goal to the next with candidates of the one before: the window
    // must go on showing the search that will really run.
    // One address left: the instruction, its reasons and a read-only draft
    // appear without another click, and read left to right in both languages.
    private static void Analysis(string language, bool isDark, string? shotDirectory)
    {
        var dialog = new CheatDiscoveryDlg(owner: null, new CheatDiscoveryVm(DiscoveryFixture.Create(code: true))) { ShowActivated = false };
        dialog.Show();
        try
        {
            Drain(dialog.Dispatcher);
            var vm = (CheatDiscoveryVm)dialog.DataContext;
            Find<TextBox>(dialog, "Operand").Text = "30";
            Select(dialog, vm, MemoryScanKind.Exact);
            Press(dialog, vm, "First");
            Select(dialog, vm, MemoryScanKind.Decreased);
            Press(dialog, vm, "Next");
            var instructions = Find<ListBox>(dialog, "Instructions");
            var draft = Find<TextBox>(dialog, "Draft");
            // Why one instruction was chosen moved behind the circled "i" on
            // the instruction list on 2026-12-24: the result stays plain and the
            // reasoning waits in the button. Its body is built while closed, so
            // the text below is read without opening it.
            var reasoning = Find<StackPanel>(dialog, "Reasoning");
            Check(!reasoning.IsVisible, language + ": the reasoning is closed until it is asked for.");
            Check(Find<ListBox>(dialog, "Candidates").Items.Count == 1 && instructions.Items.Count == 1 && instructions.SelectedItem is not null &&
                  draft.IsReadOnly && draft.Text.Contains("be32", StringComparison.Ordinal) && Find<TextBlock>(dialog, "DraftStatus").Text == vm.DraftStatus &&
                  vm.DraftStatus.Length > 0 && Find<TextBlock>(dialog, "InstructionDetail").Text == vm.InstructionDetail && vm.InstructionDetail.Length > 0 &&
                  Find<TextBlock>(dialog, "AnalysisStatus").Text == vm.AnalysisStatus && Find<Button>(dialog, "Analyze").IsEnabled,
                $"{language}: one address leads by itself to its instruction, the reasons and a read-only draft ({instructions.Items.Count}).");
            Click(Find<Button>(dialog, "Reasoning.Info"));
            Drain(dialog.Dispatcher);
            Check(reasoning.IsVisible, language + ": the circled i opens the reasoning.");
            var row = Descendants<TextBlock>(instructions).Single(text => text.Text.Length > 0);
            Check(row.Text.StartsWith("0x", StringComparison.Ordinal) && row.FlowDirection == FlowDirection.LeftToRight &&
                  draft.FlowDirection == FlowDirection.LeftToRight && instructions.FlowDirection == FlowDirection.LeftToRight,
                $"{language}: instructions and the draft read left to right: {row.Text}.");
            WindowA11y.Look(dialog);
            var content = (FrameworkElement)dialog.Content;
            Check(Descendants<TextBlock>(content).Where(text => text.IsVisible && text.Text.Length > 0).All(text => text.ActualWidth <= content.ActualWidth &&
                  !text.Text.Contains("Discovery.", StringComparison.Ordinal)), language + ": the analysis texts fit and are translated.");
            if (!string.IsNullOrWhiteSpace(shotDirectory))
            {
                ((ScrollViewer)content).ScrollToBottom();
                Drain(dialog.Dispatcher);
                Directory.CreateDirectory(shotDirectory);
                Shot(content, dialog.Background, UiText.IsRtl, Path.Combine(
                    shotDirectory, $"{(isDark ? "dark" : "light")}-{language}-CheatDiscovery-analysis.png"));
            }
        }
        finally
        {
            dialog.Close();
            Drain(dialog.Dispatcher);
        }
    }

    private static void Goals(string language)
    {
        var dialog = new CheatDiscoveryDlg(owner: null, new CheatDiscoveryVm()) { ShowActivated = false };
        dialog.Show();
        try
        {
            Drain(dialog.Dispatcher);
            var vm = (CheatDiscoveryVm)dialog.DataContext;
            var goal = Find<ComboBox>(dialog, "Goal");
            foreach (var choice in vm.Goals.Skip(1).Append(vm.Goals[0]))
            {
                Choose(goal, choice);
                Shown(choice.Goal + " chosen");
                if (vm.NeedsOperand)
                {
                    Find<TextBox>(dialog, "Operand").Text = "30";
                }

                Press(dialog, vm, "First");
                Check(vm.HasTrace, $"{language}: {choice.Goal} has a first search: {vm.Status}");
                Shown(choice.Goal + " searched");
            }

            Press(dialog, vm, "New");
            Shown("started over");

            // The way a screen reader chooses: open the list, take the item, close it.
            void Choose(ComboBox box, object item)
            {
                var peer = UIElementAutomationPeer.CreatePeerForElement(box);
                var list = (IExpandCollapseProvider)peer.GetPattern(PatternInterface.ExpandCollapse);
                list.Expand();
                Drain(dialog.Dispatcher);
                var entry = peer.GetChildren().OfType<ItemAutomationPeer>().Single(child => Equals(child.Item, item));
                ((ISelectionItemProvider)entry.GetPattern(PatternInterface.SelectionItem)).Select();
                list.Collapse();
                Drain(dialog.Dispatcher);
            }

            void Shown(string when)
            {
                foreach (var (key, expected) in new (string, object)[] { ("Goal", vm.Goal), ("ValueType", vm.ValueType), ("ScanType", vm.Filter) })
                {
                    var box = Find<ComboBox>(dialog, key);
                    _ = UIElementAutomationPeer.CreatePeerForElement(box).GetChildren();
                    // SelectedItem can hold the right value while the box shows none.
                    Check(box.SelectedIndex >= 0 && Equals(box.SelectionBoxItem, expected), $"{language}: {when}: {key} shows '{box.SelectionBoxItem}' ({box.SelectedIndex}), not {expected}.");
                    Check(box.Items.Cast<object>().All(item => !$"{item}".Contains('{')), $"{language}: {key} gives a screen reader its label, not {box.Items[0]}.");
                }
            }
        }
        finally
        {
            dialog.Close();
            Drain(dialog.Dispatcher);
        }
    }

    private static void Select(Window dialog, CheatDiscoveryVm vm, MemoryScanKind kind)
    {
        Find<ComboBox>(dialog, "ScanType").SelectedItem = vm.Filters.Single(item => item.Kind == kind);
        Drain(dialog.Dispatcher);
    }

    private static void Press(Window dialog, CheatDiscoveryVm vm, string key)
    {
        var button = Find<Button>(dialog, key);
        Check(button.IsEnabled, key + " must be enabled: " + vm.Status);
        ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)).Invoke();
        Drain(dialog.Dispatcher);
        NclEvidenceDialogT.Pump(dialog.Dispatcher, vm.Operation);
        Drain(dialog.Dispatcher);
    }

    private static T Find<T>(DependencyObject root, string key) where T : FrameworkElement =>
        Descendants<T>(root).Single(item => AutomationProperties.GetAutomationId(item) == "Discovery." + key);

    // A real click, not the command behind it: the circled "i" carries no
    // command, it handles Click, so only the event proves the button works.
    private static void Click(Button button) =>
        button.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));

    // The content over its window background; a right-to-left view is drawn
    // mirrored by RenderTargetBitmap, so it is flipped back.
    private static void Shot(FrameworkElement view, Brush background, bool rtl, string path)
    {
        var area = new Rect(0, 0, Math.Ceiling(view.ActualWidth), Math.Ceiling(view.ActualHeight));
        var source = new RenderTargetBitmap((int)area.Width, (int)area.Height, 96, 96, PixelFormats.Pbgra32);
        source.Render(view);
        var page = new DrawingVisual();
        using (var context = page.RenderOpen())
        {
            context.DrawRectangle(background, null, area);
            if (rtl)
            {
                context.PushTransform(new ScaleTransform(-1, 1, area.Width / 2, 0));
            }

            context.DrawImage(source, area);
        }

        var bitmap = new RenderTargetBitmap((int)area.Width, (int)area.Height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(page);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(path);
        encoder.Save(stream);
    }

    private static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            var child = VisualTreeHelper.GetChild(root, index);
            if (child is T match)
            {
                yield return match;
            }

            foreach (var nested in Descendants<T>(child))
            {
                yield return nested;
            }
        }
    }

    private static void Drain(Dispatcher dispatcher)
    {
        var frame = new DispatcherFrame();
        dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => frame.Continue = false));
        Dispatcher.PushFrame(frame);
    }

    private static void Check(bool condition, string message) => TestAssert.Assert(condition, message);
}
