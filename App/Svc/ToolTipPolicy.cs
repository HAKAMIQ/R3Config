using System.Windows;
using System.Windows.Controls;

namespace R3Config.Svc;

// The timing is the default value of every element, not something set when an
// element loads: WPF raises Loaded only in branches with a handler of their own,
// so a class handler for it never reached most tooltip owners.
internal static class ToolTipPolicy
{
    internal const int InitialShowDelayMs = 600;
    internal const int BetweenShowDelayMs = 150;
    internal const int ShowDurationMs = 6000;

    private static bool _registered;

    internal static void Register()
    {
        if (_registered)
        {
            return;
        }

        SetDefault(ToolTipService.InitialShowDelayProperty, InitialShowDelayMs);
        SetDefault(ToolTipService.BetweenShowDelayProperty, BetweenShowDelayMs);
        SetDefault(ToolTipService.ShowDurationProperty, ShowDurationMs);
        SetDefault(ToolTipService.ShowOnDisabledProperty, true);

        _registered = true;
    }

    private static void SetDefault(DependencyProperty property, object value) =>
        property.OverrideMetadata(typeof(FrameworkElement), new FrameworkPropertyMetadata(value));
}
