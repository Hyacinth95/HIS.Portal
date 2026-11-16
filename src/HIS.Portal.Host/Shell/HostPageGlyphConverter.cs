using System.Globalization;
using Avalonia.Data.Converters;
using HIS.Portal.Host.Navigation;
using HIS.Portal.SDK.Routing;

namespace HIS.Portal.Host.Shell;

/// <summary>
/// Maps a host page key to the Segoe Fluent Icons glyph used in the compact tab strip. Platform
/// pages keep their own glyph; any plugin page uses the package glyph. No business icon is guessed.
/// </summary>
public sealed class HostPageGlyphConverter : IValueConverter
{
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not PageKey key)
            return "\uE8A5";

        if (key == HostPageKeys.Workspace)
            return "\uECA5";
        if (key == HostPageKeys.Diagnostics)
            return "\uE9D9";
        if (!string.Equals(key.PluginId.Value, "host", StringComparison.Ordinal))
            return "\uE7B8";

        return "\uE8A5";
    }

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
