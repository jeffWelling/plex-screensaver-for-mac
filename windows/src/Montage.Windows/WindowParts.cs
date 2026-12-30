using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Media;

namespace Montage.Windows;

/// <summary>What the Options and Setup windows build alike.</summary>
internal static class WindowParts
{
    public static readonly FontFamily HeadingFont = new("Bahnschrift");

    // AccessText, because the accent style's template shows the underscore of a plain string.
    public static void SetLabel(Button button, string label)
    {
        if (button.Content is AccessText shown && shown.Text == label) return;
        button.Content = new AccessText { Text = label };
        AutomationProperties.SetName(button, label.Replace("_", "", StringComparison.Ordinal));
    }

    public static TextBlock Secondary(string text)
    {
        var block = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 6) };
        block.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
        return block;
    }

    /// <summary>Has screen readers read a live region that changed.</summary>
    public static void Announce(UIElement element) =>
        UIElementAutomationPeer.CreatePeerForElement(element)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
}
