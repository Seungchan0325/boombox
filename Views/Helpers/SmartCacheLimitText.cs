using Boombox.Core;
using Microsoft.UI.Xaml.Controls;

namespace Boombox.Views.Helpers;

/// <summary>The smart cache's size limit as text, e.g. "Up to 2 GB", for when its ComboBox is out of sight.</summary>
public static class SmartCacheLimitText
{
    public static string For(ComboBox limits, int index)
        => index >= 0 && index < limits.Items.Count && limits.Items[index] is ComboBoxItem { Content: string limit }
            ? Loc.Format("SmartCache_LimitFormat", limit)
            : string.Empty;
}
