namespace HIS.Portal.UI.Avalonia;

/// <summary>
/// S0 layer marker. The Avalonia page-factory contract (IAvaloniaPluginPageFactory) and its
/// "unmounted Control" rule are S1/P2-021 work; S0 deliberately adds no page contract here.
/// </summary>
internal static class AvaloniaLayer
{
    internal const string Stage = "S0";
}
