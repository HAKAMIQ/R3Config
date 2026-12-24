using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace R3Config.Tests;

// What a screen reader says in a window, read from the automation peers it uses
// and not from the XAML: every control that takes the keyboard and every row of
// a list has a name, and no name is a type, a record or a language key.
internal static partial class WindowA11y
{
    private static readonly SortedSet<string> Found = new(StringComparer.Ordinal);
    private static int _looked;

    // Collected over a whole gate, so that one run names every problem.
    public static void Look(DependencyObject root)
    {
        _looked++;
        Found.UnionWith(Problems(root));
    }

    public static void Verify()
    {
        var problems = Found.ToArray();
        Found.Clear();
        TestAssert.Assert(problems.Length == 0, $"{problems.Length} control(s) a screen reader cannot name:{Environment.NewLine}{string.Join(Environment.NewLine, problems)}");
        TestAssert.Assert(Problems(new Button()).Count == 1 && Problems(new Button { Content = "R3Config.Vm.Row" }).Count == 1 && Problems(new Button { Content = "OK" }).Count == 0,
            "The check itself no longer finds a control without a name.");

        // A list row is read as its item's text. The gate shows few of these lists filled.
        // Every collection of a view model counts, so a new list is checked without being named here.
        var rows = typeof(Vm.GameVm).Assembly.GetTypes()
            .Where(type => type.IsPublic)
            .SelectMany(type => type.GetProperties())
            .Select(property => property.PropertyType)
            .SelectMany(type => type.GetInterfaces().Append(type))
            .Where(type => type.IsGenericType && type.GetGenericTypeDefinition() == typeof(IEnumerable<>))
            .Select(type => type.GenericTypeArguments[0])
            .Where(type => type.Assembly == typeof(Vm.GameVm).Assembly && (type.Name.EndsWith("Vm", StringComparison.Ordinal) || type.Name.EndsWith("Choice", StringComparison.Ordinal)))
            .Append(typeof(Mdl.HCanStor))
            .Distinct()
            .ToArray();
        TestAssert.Assert(rows.Length >= 30 && rows.Contains(typeof(Vm.PlanItVm)) && rows.Contains(typeof(Vm.PatItVm)), $"The search for row types found only {rows.Length}.");
        foreach (var row in rows)
        {
            var text = row.GetMethod(nameof(ToString), Type.EmptyTypes)!;
            TestAssert.Assert(text.DeclaringType == row && !text.IsDefined(typeof(System.Runtime.CompilerServices.CompilerGeneratedAttribute), false),
                $"A screen reader reads a row of {row.Name} as its type or its record form.");
        }

        // A backup has no text of its own: the table names the row by its date.
        var made = new DateTimeOffset(2026, 1, 2, 3, 4, 0, TimeSpan.Zero);
        var advanced = new Vm.AdvVm();
        advanced.LoadBkp([new Mdl.BackupSnapshot("C:\\Backup", made, [])]);
        ICommand? none = null;
        var recovery = new View.ARecView { DataContext = new { Advanced = advanced, BkpStat = string.Empty, RstCmd = none, DelBkpCmd = none, CleanBkpCmd = none } };
        recovery.Measure(new Size(900, 600));
        recovery.Arrange(new Rect(0, 0, 900, 600));
        recovery.UpdateLayout();
        var table = Walk(recovery).OfType<DataGrid>().Single();
        var names = Rows(table, UIElementAutomationPeer.CreatePeerForElement(table)).Select(row => row.GetName()).ToArray();
        TestAssert.Assert(names.Length == 1 && names[0] == Lang.UiDate.Text(made), $"A backup is read as '{string.Join("', '", names)}'.");

        Console.WriteLine($"  screen reader names: {_looked} surfaces PASS");
    }

    // The keyboard follows the order of the tree, so the controls must lie in
    // reading order: line by line, and along the line in the text's direction.
    public static List<string> OutOfOrder(FrameworkElement content)
    {
        var problems = new List<string>();
        (Control Control, Rect Place)? before = null;
        foreach (var control in Walk(content).OfType<Control>().Where(item => item is not ListBoxItem && item.TemplatedParent is null && item.IsVisible && TakesKeyboard(item)))
        {
            var place = control.TransformToAncestor(content).TransformBounds(new Rect(control.RenderSize));
            if (KeyboardNavigation.GetTabIndex(control) != int.MaxValue ||
                (before is { } last && (place.Bottom <= last.Place.Top + 1 || (place.Top < last.Place.Bottom - 1 && place.Left < last.Place.Left - 1))))
            {
                problems.Add($"{Describe(control)} comes after {(before is { } first ? Describe(first.Control) : "nothing")} out of reading order.");
            }

            before = (control, place);
        }

        return problems;
    }

    public static List<string> Problems(DependencyObject root)
    {
        var problems = new List<string>();
        foreach (var control in Walk(root).OfType<Control>().Where(item => item.TemplatedParent is null && (item is ListBox or DataGrid || TakesKeyboard(item))))
        {
            if (UIElementAutomationPeer.CreatePeerForElement(control) is not { } peer)
            {
                problems.Add($"{Describe(control)} is unknown to a screen reader.");
                continue;
            }

            // The rows speak for a list; the box itself still needs its name.
            Check(peer.GetName(), Describe(control));
            foreach (var row in Rows(control, peer))
            {
                Check(row.GetName(), $"{Describe(control)}, row of {row.Item?.GetType().Name}");
            }
        }

        return [.. problems.Distinct()];

        void Check(string? name, string what)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                problems.Add(what + " has no name.");
            }
            else if (Technical().IsMatch(name))
            {
                problems.Add($"{what} is read as '{name}'.");
            }
        }
    }

    public static bool TakesKeyboard(Control control) =>
        control.Focusable && control.IsTabStop && KeyboardNavigation.GetIsTabStop(control) &&
        control is not (ScrollViewer or UserControl or ContentControl and not (System.Windows.Controls.Primitives.ButtonBase or Expander or ListBoxItem or TabItem));

    private static IEnumerable<ItemAutomationPeer> Rows(Control control, AutomationPeer peer)
    {
        if (control is not (ListBox or DataGrid or ComboBox))
        {
            yield break;
        }

        peer.ResetChildrenCache();
        foreach (var row in (peer.GetChildren() ?? []).OfType<ItemAutomationPeer>().Take(20))
        {
            yield return row;
        }
    }

    // Enough to find it in the XAML.
    private static string Describe(Control control)
    {
        string? Path(DependencyProperty property) => System.Windows.Data.BindingOperations.GetBinding(control, property)?.Path?.Path;
        DependencyObject? host = control;
        while (host is not null and not (UserControl or Window))
        {
            host = VisualTreeHelper.GetParent(host) ?? LogicalTreeHelper.GetParent(host);
        }

        var name = control.Name.Length > 0 ? control.Name : System.Windows.Automation.AutomationProperties.GetAutomationId(control);
        var source = control is ItemsControl ? Path(ItemsControl.ItemsSourceProperty) : control is System.Windows.Controls.Primitives.ButtonBase
            ? Path(System.Windows.Controls.Primitives.ButtonBase.CommandProperty) : (control.DataContext?.GetType().Name);
        return $"{host?.GetType().Name}: {control.GetType().Name} '{name}' {source}";
    }

    // Windows of the gate are measured without being shown, so IsVisible does
    // not say what they would show.
    private static IEnumerable<DependencyObject> Walk(DependencyObject root)
    {
        if (root is UIElement { Visibility: not Visibility.Visible })
        {
            yield break;
        }

        yield return root;
        for (var at = 0; at < VisualTreeHelper.GetChildrenCount(root); at++)
        {
            foreach (var item in Walk(VisualTreeHelper.GetChild(root, at)))
            {
                yield return item;
            }
        }
    }

    // R3Config.Vm.Row, System.Windows.Controls.X, "Row { Address = 1 }", "Discovery.First"
    [GeneratedRegex(@"\b(R3Config|System)\.\w+|\{ \w+ = |^[A-Z]\w+(\.[A-Z]\w+)+$", RegexOptions.CultureInvariant)]
    private static partial Regex Technical();
}
