using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Threading;

namespace R3Config.Ctrl;

// Status texts that a screen reader says when they change. LiveSetting alone
// says nothing in WPF: the program must raise LiveRegionChanged itself, after
// the new text is in the element
// (https://learn.microsoft.com/accessibility-tools-docs/items/wpf/text_livesetting).
// Text gets the same binding as the TextBlock's own text.
public static class Announce
{
    public static readonly DependencyProperty TextProperty = DependencyProperty.RegisterAttached(
        "Text", typeof(string), typeof(Announce), new PropertyMetadata(null, OnText));

    private static readonly DependencyProperty PendingProperty = DependencyProperty.RegisterAttached(
        "Pending", typeof(bool), typeof(Announce), new PropertyMetadata(false));

    // Tests run without a screen reader, when no client listens for the event.
    internal static event Action<TextBlock>? Announced;

    public static string? GetText(DependencyObject element) => (string?)element.GetValue(TextProperty);

    public static void SetText(DependencyObject element, string? value) => element.SetValue(TextProperty, value);

    public static void Bind(TextBlock text, string path) => text.SetBinding(TextProperty, new Binding(path) { Mode = BindingMode.OneWay });

    private static void OnText(DependencyObject element, DependencyPropertyChangedEventArgs change)
    {
        if (element is not TextBlock text)
        {
            return;
        }

        AutomationProperties.SetLiveSetting(text, AutomationLiveSetting.Polite);
        // The text a screen opens with is read with the screen, not announced.
        if (!text.IsLoaded || string.IsNullOrWhiteSpace(change.NewValue as string) || (bool)text.GetValue(PendingProperty))
        {
            return;
        }

        // After binding and layout; several changes in one go are one announcement.
        text.SetValue(PendingProperty, true);
        text.Dispatcher.BeginInvoke(DispatcherPriority.Background, () => Raise(text));
    }

    private static void Raise(TextBlock text)
    {
        text.ClearValue(PendingProperty);
        if (!text.IsVisible || string.IsNullOrWhiteSpace(text.Text))
        {
            return;
        }

        Announced?.Invoke(text);
        if (AutomationPeer.ListenerExists(AutomationEvents.LiveRegionChanged))
        {
            UIElementAutomationPeer.CreatePeerForElement(text)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
        }
    }
}
