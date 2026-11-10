using Avalonia.Controls;
using HIS.Portal.SDK.Plugins;

namespace HIS.Portal.UI.Avalonia;

/// <summary>
/// Avalonia page factory contract (task P2-021). The factory is called on the UI thread and must
/// return an <b>unmounted</b> <see cref="Control"/>: not attached to a visual tree, not wrapped in
/// a <see cref="Window"/> and not owning a <see cref="TopLevel"/>. The host is the only component
/// allowed to mount a view into a tab.
/// </summary>
public interface IAvaloniaPluginPageFactory : IPluginPageFactory
{
    /// <summary>
    /// Creates the view for <paramref name="page"/>. Implementations must not touch parent
    /// controls, must not create windows and must not start UI loops.
    /// </summary>
    Control CreateView(IPluginPage page);
}

/// <summary>
/// Small, allocation-free checks used by hosts and tests to assert the "unmounted Control" rule.
/// </summary>
public static class AvaloniaPageView
{
    /// <summary>True when the control has no parent and no containing top level.</summary>
    public static bool IsUnmounted(Control control)
    {
        ArgumentNullException.ThrowIfNull(control);
        return control.Parent is null && TopLevel.GetTopLevel(control) is null;
    }

    /// <summary>True when the control is attached to a visual tree / top level.</summary>
    public static bool IsMounted(Control control) => !IsUnmounted(control);
}
