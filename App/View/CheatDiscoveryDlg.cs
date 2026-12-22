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
        Title = Get("Title");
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

        var panel = new StackPanel { Margin = new Thickness(20) };
        panel.Children.Add(Bound(nameof(CheatDiscoveryVm.SourceTitle)));
        var game = Marked(nameof(CheatDiscoveryVm.GameStatus), "GameStatus");
        Announce.Bind(game, nameof(CheatDiscoveryVm.GameStatus));
        panel.Children.Add(game);
        panel.Children.Add(Launcher());
        panel.Children.Add(Marked(nameof(CheatDiscoveryVm.SourceNote), "Connection"));
        var connect = Action("Connect", _vm.ConnectCmd, "FluentButton.Primary");
        connect.HorizontalAlignment = HorizontalAlignment.Left;
        ShowWhen(connect, nameof(CheatDiscoveryVm.Connected), false);
        panel.Children.Add(connect);
        var guide = Bound(nameof(CheatDiscoveryVm.Guide));
        guide.Margin = new Thickness(0, 8, 0, 4);
        AutomationProperties.SetAutomationId(guide, "Discovery.Guide");
        panel.Children.Add(guide);
        panel.Children.Add(Marked(nameof(CheatDiscoveryVm.Coverage), "Coverage"));
        panel.Children.Add(Marked(nameof(CheatDiscoveryVm.Excluded), "Excluded"));
        var goal = new ComboBox { DisplayMemberPath = nameof(CheatDiscoveryVm.GoalChoice.Label) };
        goal.SetBinding(ItemsControl.ItemsSourceProperty, nameof(CheatDiscoveryVm.Goals));
        goal.SetBinding(Selector.SelectedItemProperty, nameof(CheatDiscoveryVm.Goal));
        AddField(panel, "Goal", goal);
        panel.Children.Add(Marked(nameof(CheatDiscoveryVm.GoalHint), "GoalHint"));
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

        var buttons = new WrapPanel { Margin = new Thickness(0, 12, 0, 8) };
        var first = Action("First", _vm.FirstCmd, "FluentButton.Primary");
        ShowWhen(first, nameof(CheatDiscoveryVm.HasTrace), false);
        buttons.Children.Add(first);
        var next = Action("Next", _vm.NextCmd, "FluentButton.Primary");
        ShowWhen(next, nameof(CheatDiscoveryVm.HasTrace), true);
        buttons.Children.Add(next);
        buttons.Children.Add(Action("New", _vm.NewCmd, "FluentButton.Secondary"));
        buttons.Children.Add(Action("Cancel", _vm.CancelCmd, "FluentButton.Secondary"));
        panel.Children.Add(buttons);
        var busy = new StackPanel { Margin = new Thickness(0, 0, 0, 8) };
        var progress = new ProgressBar { Height = 4, Maximum = 100 };
        progress.SetBinding(RangeBase.ValueProperty, new Binding(nameof(CheatDiscoveryVm.ProgressPercent)) { Mode = BindingMode.OneWay });
        progress.SetBinding(ProgressBar.IsIndeterminateProperty, new Binding(nameof(CheatDiscoveryVm.ProgressKnown)) { Converter = new Not() });
        AutomationProperties.SetName(progress, Get("Working"));
        AutomationProperties.SetAutomationId(progress, "Discovery.Progress");
        busy.Children.Add(progress);
        busy.Children.Add(Marked(nameof(CheatDiscoveryVm.ProgressText), "ProgressText"));
        ShowWhen(busy, nameof(CheatDiscoveryVm.Busy), true);
        panel.Children.Add(busy);

        panel.Children.Add(Label("Evidence"));
        var status = Bound(nameof(CheatDiscoveryVm.Status));
        Announce.Bind(status, nameof(CheatDiscoveryVm.Status));
        panel.Children.Add(status);
        AddField(panel, "Candidates", List(
            nameof(CheatDiscoveryVm.CandidateRow.Display), nameof(CheatDiscoveryVm.Candidates), nameof(CheatDiscoveryVm.Selected), 128));
        panel.Children.Add(Analysis());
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

    private StackPanel Launcher()
    {
        var panel = new StackPanel { Margin = new Thickness(0, 0, 0, 8) };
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
        panel.Children.Add(watch);
        var launch = Action("Launch", _vm.LaunchCmd, "FluentButton.Primary");
        launch.HorizontalAlignment = HorizontalAlignment.Left;
        launch.Margin = new Thickness(0, 8, 0, 0);
        panel.Children.Add(launch);
        ShowWhen(panel, nameof(CheatDiscoveryVm.ShowLauncher), true);
        return panel;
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
        var status = Marked(nameof(CheatDiscoveryVm.AnalysisStatus), "AnalysisStatus");
        Announce.Bind(status, nameof(CheatDiscoveryVm.AnalysisStatus));
        panel.Children.Add(status);
        AddField(panel, "Instructions", List(
            nameof(CheatDiscoveryVm.InstructionRow.Display), nameof(CheatDiscoveryVm.Instructions), nameof(CheatDiscoveryVm.SelectedInstruction), 96));
        panel.Children.Add(Marked(nameof(CheatDiscoveryVm.InstructionDetail), "InstructionDetail"));
        panel.Children.Add(Label("Verify"));
        panel.Children.Add(Marked(nameof(CheatDiscoveryVm.VerifyHint), "VerifyHint"));
        var verify = Action("VerifyWriter", _vm.VerifyCmd, "FluentButton.Secondary");
        verify.HorizontalAlignment = HorizontalAlignment.Left;
        panel.Children.Add(verify);
        var verified = Marked(nameof(CheatDiscoveryVm.VerifyStatus), "VerifyStatus");
        Announce.Bind(verified, nameof(CheatDiscoveryVm.VerifyStatus));
        panel.Children.Add(verified);
        panel.Children.Add(Marked(nameof(CheatDiscoveryVm.DraftStatus), "DraftStatus"));
        var draft = TextBox(nameof(CheatDiscoveryVm.DraftText), true);
        draft.Height = 150;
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
        preview.Height = 112;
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

    private static void AddField(Panel panel, string key, Control control)
    {
        var label = Label(key);
        label.Margin = new Thickness(0, 8, 0, 2);
        AutomationProperties.SetLabeledBy(control, label);
        AutomationProperties.SetAutomationId(control, "Discovery." + key);
        panel.Children.Add(label);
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
        var list = new ListBox
        {
            Height = height,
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
