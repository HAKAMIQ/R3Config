using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Threading;
using R3Config.Ctrl;
using R3Config.Lang;
using R3Config.Vm;

namespace R3Config.View;

internal sealed class CheatDiscoveryDlg : Window
{
    private readonly CheatDiscoveryVm _vm;

    private readonly DispatcherTimer _timer;

    public CheatDiscoveryDlg(Window? owner, CheatDiscoveryVm vm)
    {
        _vm = vm;
        Owner = owner;
        // The tag is in the title too, so the task bar and the window list say
        // it as plainly as the badge inside does (owner, 2026-12-24).
        Title = Get("TitleExperimental");
        Width = 700;
        Height = 690;
        MinWidth = 520;
        MinHeight = 520;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        SetResourceReference(FlowDirectionProperty, "App.FlowDirection");
        SetResourceReference(LanguageProperty, "App.XmlLanguage");
        SetResourceReference(BackgroundProperty, "Surface.Background");
        SetResourceReference(ForegroundProperty, "Text.Primary");
        SetResourceReference(FontFamilyProperty, "Type.Font.Body");
        DataContext = _vm;

        // Three steps, each in its own card, instead of one long column: the
        // user reads "which game", then "what to search for", then "what came
        // out". Every explanation that is not needed to act waits inside a
        // circled "i" beside the thing it explains, so the card carries the
        // decision and the words come only when they are asked for (owner,
        // 2026-12-24: fewer words on screen, the detail in the button).
        var panel = new StackPanel { Margin = new Thickness(20) };
        panel.Children.Add(ExperimentalBadge());
        panel.Children.Add(Bound(nameof(CheatDiscoveryVm.SourceTitle)));
        panel.Children.Add(Card("Step.Game", GameStep()));
        panel.Children.Add(Card("Step.Search", SearchStep(), SearchHelp()));
        panel.Children.Add(Card("Step.Result", ResultStep()));
        panel.Children.Add(Advanced());
        Content = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };

        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _timer.Tick += (_, _) => _ = _vm.ObserveAsync();
        Loaded += (_, _) =>
        {
            _timer.Start();
            _ = _vm.ObserveAsync();
        };
    }

    // Step one: which game. The status line, the launcher and the consent to
    // read it. Nothing here needs a search to have been run.
    private StackPanel GameStep()
    {
        var panel = new StackPanel();
        var game = Marked(nameof(CheatDiscoveryVm.GameStatus), "GameStatus");
        Announce.Bind(game, nameof(CheatDiscoveryVm.GameStatus));
        panel.Children.Add(game);
        panel.Children.Add(Launcher());
        AddSummary(panel, nameof(CheatDiscoveryVm.SourceNote), "Connection");
        var connect = Action("Connect", _vm.ConnectCmd, "FluentButton.Primary");
        connect.HorizontalAlignment = HorizontalAlignment.Left;
        connect.Margin = new Thickness(0, 8, 0, 0);
        ShowWhen(connect, nameof(CheatDiscoveryVm.Connected), false);
        panel.Children.Add(connect);
        return panel;
    }

    // Step two: what to search for. The four choices and the two buttons are
    // the whole of it; how the scan works and what it skips wait in the card's
    // own button, and what to do for the chosen goal in the goal's button.
    private StackPanel SearchStep()
    {
        var panel = new StackPanel();
        var goal = new ComboBox { DisplayMemberPath = nameof(CheatDiscoveryVm.GoalChoice.Label) };
        goal.SetBinding(ItemsControl.ItemsSourceProperty, nameof(CheatDiscoveryVm.Goals));
        goal.SetBinding(Selector.SelectedItemProperty, nameof(CheatDiscoveryVm.Goal));
        // What to do for the chosen goal is the longest text in the window. It
        // tells the user what to press in the game, which is an instruction and
        // not a fact about the search, so it waits in the goal's own button.
        var hint = Marked(nameof(CheatDiscoveryVm.GoalHint), "GoalHint");
        hint.SetResourceReference(StyleProperty, "SectionCaptionText");
        AddField(panel, "Goal", goal, Explain("GoalHelp", hint));
        var picker = new ComboBox { DisplayMemberPath = nameof(CheatDiscoveryVm.ValueChoice.Label) };
        picker.SetBinding(ItemsControl.ItemsSourceProperty, nameof(CheatDiscoveryVm.ValueTypes));
        picker.SetBinding(Selector.SelectedItemProperty, nameof(CheatDiscoveryVm.ValueType));
        AddField(panel, "ValueType", picker);
        var filter = new ComboBox { DisplayMemberPath = nameof(CheatDiscoveryVm.FilterChoice.Label) };
        KeepShown(filter);
        filter.SetBinding(ItemsControl.ItemsSourceProperty, nameof(CheatDiscoveryVm.StageFilters));
        filter.SetBinding(Selector.SelectedItemProperty, nameof(CheatDiscoveryVm.Filter));
        AddField(panel, "ScanType", filter);
        var value = new StackPanel();
        AddField(value, "Operand", TextBox(nameof(CheatDiscoveryVm.Operand)));
        ShowWhen(value, nameof(CheatDiscoveryVm.NeedsOperand), true);
        panel.Children.Add(value);
        var upper = new StackPanel();
        AddField(upper, "Upper", TextBox(nameof(CheatDiscoveryVm.Upper)));
        ShowWhen(upper, nameof(CheatDiscoveryVm.NeedsUpper), true);
        panel.Children.Add(upper);

        var buttons = new WrapPanel { Margin = new Thickness(0, 12, 0, 0) };
        var first = Action("First", _vm.FirstCmd, "FluentButton.Primary");
        ShowWhen(first, nameof(CheatDiscoveryVm.HasTrace), false);
        buttons.Children.Add(first);
        var next = Action("Next", _vm.NextCmd, "FluentButton.Primary");
        ShowWhen(next, nameof(CheatDiscoveryVm.HasTrace), true);
        buttons.Children.Add(next);
        buttons.Children.Add(Action("New", _vm.NewCmd, "FluentButton.Secondary"));
        buttons.Children.Add(Action("Cancel", _vm.CancelCmd, "FluentButton.Secondary"));
        panel.Children.Add(buttons);

        var busy = new StackPanel { Margin = new Thickness(0, 8, 0, 0) };
        var progress = new ProgressBar { Height = 4, Maximum = 100 };
        progress.SetBinding(RangeBase.ValueProperty, new Binding(nameof(CheatDiscoveryVm.ProgressPercent)) { Mode = BindingMode.OneWay });
        progress.SetBinding(ProgressBar.IsIndeterminateProperty, new Binding(nameof(CheatDiscoveryVm.ProgressKnown)) { Converter = new Not() });
        AutomationProperties.SetName(progress, Get("Working"));
        AutomationProperties.SetAutomationId(progress, "Discovery.Progress");
        busy.Children.Add(progress);
        busy.Children.Add(Marked(nameof(CheatDiscoveryVm.ProgressText), "ProgressText"));
        ShowWhen(busy, nameof(CheatDiscoveryVm.Busy), true);
        panel.Children.Add(busy);
        var coverage = Marked(nameof(CheatDiscoveryVm.Coverage), "Coverage");
        coverage.Margin = new Thickness(0, 8, 0, 0);
        coverage.SetResourceReference(StyleProperty, "SectionCaptionText");
        panel.Children.Add(coverage);
        return panel;
    }

    // Step three: what came out. The addresses left, then the instruction and
    // the draft made from them.
    private StackPanel ResultStep()
    {
        var panel = new StackPanel();
        var status = Bound(nameof(CheatDiscoveryVm.Status));
        Announce.Bind(status, nameof(CheatDiscoveryVm.Status));
        panel.Children.Add(status);
        AddField(panel, "Candidates", List(
            nameof(CheatDiscoveryVm.CandidateRow.Display), nameof(CheatDiscoveryVm.Candidates), nameof(CheatDiscoveryVm.Selected), 128));
        panel.Children.Add(Analysis());
        return panel;
    }

    private StackPanel Launcher()
    {
        var panel = new StackPanel { Margin = new Thickness(0, 8, 0, 0) };
        // Game names are mostly Latin and end in a bracket, which a right-to-left
        // line would move to the front. WPF ignores direction marks, so the name
        // itself reads left to right, at the start of the line.
        var name = new FrameworkElementFactory(typeof(TextBlock));
        name.SetBinding(TextBlock.TextProperty, new Binding(nameof(CheatDiscoveryVm.GameChoice.Label)));
        name.SetValue(FlowDirectionProperty, FlowDirection.LeftToRight);
        name.SetValue(HorizontalAlignmentProperty, HorizontalAlignment.Left);
        var games = new ComboBox { ItemTemplate = new DataTemplate { VisualTree = name } };
        KeepShown(games);
        games.SetBinding(ItemsControl.ItemsSourceProperty, nameof(CheatDiscoveryVm.Games));
        games.SetBinding(Selector.SelectedItemProperty, nameof(CheatDiscoveryVm.SelectedGame));
        games.SetBinding(IsEnabledProperty, nameof(CheatDiscoveryVm.CanChooseGame));
        AddField(panel, "Game", games);
        var watch = new CheckBox { Content = Label("ForWatch"), Margin = new Thickness(0, 8, 0, 0) };
        watch.SetBinding(ToggleButton.IsCheckedProperty, nameof(CheatDiscoveryVm.ForWatch));
        AutomationProperties.SetName(watch, Get("ForWatch"));
        AutomationProperties.SetAutomationId(watch, "Discovery.ForWatch");
        if (CheatDiscoveryVm.WatchOffered)
        {
            panel.Children.Add(watch);
        }

        var launch = Action("Launch", _vm.LaunchCmd, "FluentButton.Primary");
        launch.HorizontalAlignment = HorizontalAlignment.Left;
        launch.Margin = new Thickness(0, 8, 0, 0);
        panel.Children.Add(launch);

        // A button that cannot be pressed has to say why, or it reads as broken.
        var hint = Marked(nameof(CheatDiscoveryVm.LaunchHint), "LaunchHint");
        hint.Margin = new Thickness(0, 4, 0, 0);
        hint.SetResourceReference(StyleProperty, "SectionCaptionText");
        hint.SetBinding(VisibilityProperty, new Binding(nameof(CheatDiscoveryVm.LaunchHint)) { Converter = new VisibleWhenFilled() });
        panel.Children.Add(hint);
        ShowWhen(panel, nameof(CheatDiscoveryVm.ShowLauncher), true);
        return panel;
    }

    // The window says what it is before it says anything else: this feature is
    // still being tested, so the user is told plainly rather than finding out
    // from a search that returns nothing (owner, 2026-12-24). One warning tag
    // and one sentence, on the warning surface the rest of the program already
    // uses for the same purpose.
    private static Border ExperimentalBadge()
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal };

        var glyph = new TextBlock
        {
            Text = "\uE7BA",
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0)
        };
        glyph.SetResourceReference(StyleProperty, "IconGlyphText");
        glyph.SetResourceReference(ForegroundProperty, "Status.Warning");
        row.Children.Add(glyph);

        var tag = new TextBlock
        {
            Text = Get("Experimental"),
            VerticalAlignment = VerticalAlignment.Center,
            FontWeight = FontWeights.SemiBold
        };
        tag.SetResourceReference(StyleProperty, "Type.BodyStrong");
        tag.SetResourceReference(ForegroundProperty, "Status.Warning");
        row.Children.Add(tag);

        var note = new TextBlock
        {
            Text = Get("ExperimentalNote"),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 4, 0, 0)
        };
        note.SetResourceReference(StyleProperty, "Type.Caption");

        var inside = new StackPanel();
        inside.Children.Add(row);
        inside.Children.Add(note);

        var badge = new Border
        {
            Child = inside,
            Padding = new Thickness(12, 8, 12, 8),
            CornerRadius = new CornerRadius(4),
            Margin = new Thickness(0, 0, 0, 4)
        };
        badge.SetResourceReference(Border.BackgroundProperty, "Status.WarningSurface");

        // One accessible name for the whole badge, so a screen reader reads the
        // tag and the sentence as a single announcement instead of two stray
        // fragments ahead of the first step.
        AutomationProperties.SetName(badge, Get("Experimental") + ". " + Get("ExperimentalNote"));
        AutomationProperties.SetAutomationId(badge, "Discovery.Experimental");
        return badge;
    }

    // A titled card around one step. The title carries the step's accessible
    // name, so a screen reader announces which step it entered.
    private static Border Card(string key, UIElement content) => Card(key, content, null);

    private static Border Card(string key, UIElement content, Reveal? explain)
    {
        var inside = new StackPanel();
        var title = new TextBlock { Text = Get(key), TextWrapping = TextWrapping.Wrap };
        title.SetResourceReference(StyleProperty, "SectionTitleText");
        title.Margin = new Thickness(0, 0, 0, 8);
        if (explain is null)
        {
            inside.Children.Add(title);
        }
        else
        {
            title.VerticalAlignment = VerticalAlignment.Center;
            inside.Children.Add(Headed(title, explain.Toggle));
            inside.Children.Add(explain.Body);
        }

        inside.Children.Add(content);
        var card = new Border { Child = inside, Margin = new Thickness(0, 12, 0, 0) };
        card.SetResourceReference(StyleProperty, "SectionCard");
        AutomationProperties.SetName(card, Get(key));
        AutomationProperties.SetAutomationId(card, "Discovery." + key);
        return card;
    }

    // A circled "i" and the explanation it opens underneath it. Closed until it
    // is pressed: the card asks for a decision, and the words that only explain
    // wait in the button. A header row carrying the same words costs a line of
    // the window even when nobody wants them; this costs none.
    //
    // The body stays in the visual tree while it is closed, so a screen reader
    // and the UI gate still reach it. A floating popup builds its own tree,
    // where neither can follow it.
    private static Reveal Explain(string key, params UIElement[] content) =>
        Explain(key, key, content);

    private static Reveal Explain(string key, string labelKey, params UIElement[] content)
    {
        var body = new StackPanel { Visibility = Visibility.Collapsed, Margin = new Thickness(0, 0, 0, 4) };
        foreach (var child in content)
        {
            body.Children.Add(child);
        }

        AutomationProperties.SetName(body, Get(labelKey));
        AutomationProperties.SetAutomationId(body, "Discovery." + key);

        var glyph = new TextBlock { Text = "\uE946", IsHitTestVisible = false };
        glyph.SetResourceReference(StyleProperty, "IconGlyphText");
        var toggle = new Button { Content = glyph, VerticalAlignment = VerticalAlignment.Center, ToolTip = Get(labelKey) };
        toggle.SetResourceReference(StyleProperty, "FluentButton.Icon");
        AutomationProperties.SetName(toggle, Get(labelKey));
        AutomationProperties.SetAutomationId(toggle, "Discovery." + key + ".Info");
        toggle.Click += (_, _) => body.Visibility =
            body.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
        return new Reveal(toggle, body);
    }

    // How the scan works and what it cannot reach explains the whole step, so
    // it hangs on the card's own title rather than on any one field.
    private static Reveal SearchHelp()
    {
        var guide = Bound(nameof(CheatDiscoveryVm.Guide));
        AutomationProperties.SetAutomationId(guide, "Discovery.Guide");
        return Explain("Help", guide, Marked(nameof(CheatDiscoveryVm.Excluded), "Excluded"));
    }

    // A title and its button on the trailing edge of one line. The grid follows
    // the interface direction, so the button lands away from the words in both
    // languages without either being named here.
    private static Grid Headed(UIElement header, UIElement trailing)
    {
        var row = new Grid();
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(header, 0);
        Grid.SetColumn(trailing, 1);
        row.Children.Add(header);
        row.Children.Add(trailing);
        return row;
    }

    private sealed record Reveal(Button Toggle, StackPanel Body);

    private void AddCheck(StackPanel panel)
    {
        panel.Children.Add(Label("Verify"));
        panel.Children.Add(Marked(nameof(CheatDiscoveryVm.VerifyHint), "VerifyHint"));
        var verify = Action("VerifyWriter", _vm.VerifyCmd, "FluentButton.Secondary");
        verify.HorizontalAlignment = HorizontalAlignment.Left;
        panel.Children.Add(verify);
        var verified = Marked(nameof(CheatDiscoveryVm.VerifyStatus), "VerifyStatus");
        Announce.Bind(verified, nameof(CheatDiscoveryVm.VerifyStatus));
        panel.Children.Add(verified);
    }

    // From the one address to the instruction and a draft. It starts by itself
    // when one address is left; the button repeats it for the selected row.
    private StackPanel Analysis()
    {
        var panel = new StackPanel { Margin = new Thickness(0, 12, 0, 0) };
        panel.Children.Add(Label("Analysis"));
        var analyze = Action("Analyze", _vm.AnalyzeCmd, "FluentButton.Secondary");
        analyze.HorizontalAlignment = HorizontalAlignment.Left;
        panel.Children.Add(analyze);
        AddSummary(panel, nameof(CheatDiscoveryVm.AnalysisStatus), "AnalysisStatus", announce: true);
        AddField(
            panel,
            "Instructions",
            List(nameof(CheatDiscoveryVm.InstructionRow.Display), nameof(CheatDiscoveryVm.Instructions), nameof(CheatDiscoveryVm.SelectedInstruction), 96),
            Explain("Reasoning", Marked(nameof(CheatDiscoveryVm.InstructionDetail), "InstructionDetail")));
        if (CheatDiscoveryVm.WatchOffered)
        {
            AddCheck(panel);
        }

        AddSummary(panel, nameof(CheatDiscoveryVm.DraftStatus), "DraftStatus");
        var draft = TextBox(nameof(CheatDiscoveryVm.DraftText), true);
        draft.MinHeight = 64;
        draft.MaxHeight = 150;
        draft.FlowDirection = FlowDirection.LeftToRight;
        draft.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        draft.HorizontalScrollBarVisibility = ScrollBarVisibility.Auto;
        AddField(panel, "Draft", draft);
        return panel;
    }

    // Nothing in here is needed to find a value.
    private Expander Advanced()
    {
        var panel = new StackPanel { Margin = new Thickness(0, 4, 0, 0) };
        var hex = new CheckBox { Content = Get("Hex"), Margin = new Thickness(0, 4, 0, 0) };
        hex.SetBinding(ToggleButton.IsCheckedProperty, nameof(CheatDiscoveryVm.HexInput));
        AutomationProperties.SetAutomationId(hex, "Discovery.Hex");
        panel.Children.Add(hex);
        panel.Children.Add(Bound(nameof(CheatDiscoveryVm.SnapshotStatus)));
        panel.Children.Add(Bound(nameof(CheatDiscoveryVm.EvidenceDetail)));
        var session = TextBox(nameof(CheatDiscoveryVm.SessionIdentity), true);
        session.TextWrapping = TextWrapping.Wrap;
        AddField(panel, "Session", session);
        var error = TextBox(nameof(CheatDiscoveryVm.ErrorDetail), true);
        error.TextWrapping = TextWrapping.Wrap;
        AddField(panel, "ErrorDetail", error);
        var find = Action("FindPointers", _vm.PointerCmd, "FluentButton.Secondary");
        find.HorizontalAlignment = HorizontalAlignment.Left;
        find.Margin = new Thickness(0, 8, 0, 0);
        panel.Children.Add(find);
        AddField(panel, "Pointers", List(
            nameof(CheatDiscoveryVm.PointerRow.Display), nameof(CheatDiscoveryVm.Pointers), nameof(CheatDiscoveryVm.SelectedPointer), 72));
        var preview = TextBox(nameof(CheatDiscoveryVm.ExportPreview), true);
        preview.MinHeight = 48;
        preview.MaxHeight = 112;
        preview.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        AddField(panel, "Export", preview);
        var expander = new Expander { Header = Label("Advanced"), Content = panel, Margin = new Thickness(0, 12, 0, 0) };
        AutomationProperties.SetName(expander, Get("Advanced"));
        AutomationProperties.SetAutomationId(expander, "Discovery.Advanced");
        return expander;
    }

    protected override void OnClosed(EventArgs e)
    {
        _timer.Stop();
        _vm.Close();
        base.OnClosed(e);
    }

    // A new list without the old choice: while WPF clears the selection, the
    // binding already brings the new choice, which is then held but not shown.
    private static void KeepShown(ComboBox box) => box.SelectionChanged += (_, _) =>
    {
        if (box.SelectedIndex < 0 && box.SelectedItem is { } chosen && box.Items.IndexOf(chosen) is >= 0 and var index)
        {
            box.SetCurrentValue(Selector.SelectedIndexProperty, index);
        }
    };

    // A status says one sentence on screen. What it adds after that is an
    // explanation, so it waits in a circled "i" beside the line; when there is
    // nothing more to say, no button appears at all. The whole text stays in
    // the tree under its own name, so a screen reader reads all of it and the
    // gate still finds it (owner, 2026-12-24: no crowding anywhere).
    private static void AddSummary(Panel panel, string property, string key, bool announce = false)
    {
        var line = new TextBlock { TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
        line.SetResourceReference(StyleProperty, "Type.Body");
        line.SetBinding(TextBlock.TextProperty, new Binding(property) { Converter = new FirstSentence() });
        AutomationProperties.SetAutomationId(line, "Discovery." + key + ".Line");

        var full = Marked(property, key);
        if (announce)
        {
            Announce.Bind(full, property);
        }

        var more = Explain(key + ".More", "More", full);
        more.Toggle.SetBinding(VisibilityProperty, new Binding(property) { Converter = new HasMore() });
        panel.Children.Add(Headed(line, more.Toggle));
        panel.Children.Add(more.Body);
    }

    // A full stop ends a sentence only when a space follows it, so "0.01 MiB",
    // "RPCS3.log" and "v1.00" are never cut in half.
    private static int SentenceEnd(string text)
    {
        for (var index = 0; index < text.Length - 1; index++)
        {
            if (text[index] is '.' or '!' or '?' or '\u061F' && text[index + 1] == ' ')
            {
                return index + 1;
            }
        }

        return -1;
    }

    private sealed class FirstSentence : IValueConverter
    {
        public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        {
            var text = value as string ?? string.Empty;
            var end = SentenceEnd(text);
            return end < 0 ? text : text[..end];
        }

        public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
            throw new NotSupportedException();
    }

    private sealed class HasMore : IValueConverter
    {
        public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
            SentenceEnd(value as string ?? string.Empty) < 0 ? Visibility.Collapsed : Visibility.Visible;

        public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
            throw new NotSupportedException();
    }

    private static void AddField(Panel panel, string key, Control control) =>
        AddField(panel, key, control, null);

    private static void AddField(Panel panel, string key, Control control, Reveal? explain)
    {
        var label = Label(key);
        label.Margin = new Thickness(0, 8, 0, 2);
        AutomationProperties.SetLabeledBy(control, label);
        AutomationProperties.SetAutomationId(control, "Discovery." + key);
        if (explain is null)
        {
            panel.Children.Add(label);
        }
        else
        {
            label.VerticalAlignment = VerticalAlignment.Center;
            panel.Children.Add(Headed(label, explain.Toggle));
            panel.Children.Add(explain.Body);
        }

        panel.Children.Add(control);
    }

    private static void ShowWhen(FrameworkElement element, string property, bool value)
    {
        element.SetBinding(VisibilityProperty, new Binding(property) { Converter = new VisibleWhen(value) });
    }

    private sealed class VisibleWhen(bool expected) : IValueConverter
    {
        public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
            value is bool actual && actual == expected ? Visibility.Visible : Visibility.Collapsed;

        public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
            throw new NotSupportedException();
    }

    // Empty explanatory lines must take no room, or the card keeps a gap where
    // a sentence used to be.
    private sealed class VisibleWhenFilled : IValueConverter
    {
        public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
            string.IsNullOrWhiteSpace(value as string) ? Visibility.Collapsed : Visibility.Visible;

        public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
            throw new NotSupportedException();
    }

    private sealed class Not : IValueConverter
    {
        public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => value is not true;

        public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
            throw new NotSupportedException();
    }

    private static TextBlock Label(string key)
    {
        var text = new TextBlock { Text = Get(key), TextWrapping = TextWrapping.Wrap };
        text.SetResourceReference(StyleProperty, "Type.Body");
        return text;
    }

    private static TextBlock Marked(string property, string key)
    {
        var text = Bound(property);
        AutomationProperties.SetAutomationId(text, "Discovery." + key);
        return text;
    }

    private static TextBlock Bound(string property)
    {
        var text = new TextBlock { TextWrapping = TextWrapping.Wrap };
        text.SetBinding(TextBlock.TextProperty, property);
        text.SetResourceReference(StyleProperty, "Type.Body");
        return text;
    }

    // Addresses and bytes read left to right in both languages. The rows say so
    // themselves: the application's text style would follow the language.
    private static ListBox List(string display, string items, string selected, double height)
    {
        var row = new FrameworkElementFactory(typeof(TextBlock));
        row.SetBinding(TextBlock.TextProperty, new Binding(display));
        row.SetValue(FlowDirectionProperty, FlowDirection.LeftToRight);
        // A ceiling, not a fixed height: an empty or short list must not hold
        // open a box the size it would need when full.
        var list = new ListBox
        {
            MinHeight = 48,
            MaxHeight = height,
            ItemTemplate = new DataTemplate { VisualTree = row },
            FlowDirection = FlowDirection.LeftToRight
        };
        list.SetBinding(ItemsControl.ItemsSourceProperty, items);
        list.SetBinding(Selector.SelectedItemProperty, selected);
        return list;
    }

    private static TextBox TextBox(string property, bool readOnly = false)
    {
        var text = new TextBox { IsReadOnly = readOnly, MaxLength = readOnly ? 0 : 128 };
        text.SetResourceReference(StyleProperty, "TechnicalTextBox");
        text.SetBinding(System.Windows.Controls.TextBox.TextProperty, new Binding(property)
        {
            Mode = readOnly ? BindingMode.OneWay : BindingMode.TwoWay,
            UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged
        });
        return text;
    }

    private static Button Action(string key, ICommand command, string style)
    {
        var button = new Button { Content = Get(key), Command = command, Margin = new Thickness(2) };
        AutomationProperties.SetAutomationId(button, "Discovery." + key);
        button.SetResourceReference(StyleProperty, style);
        return button;
    }

    private static string Get(string key) => UiText.GetText("Discovery." + key);
}
