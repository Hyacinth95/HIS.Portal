using System.Text.Json;
using Avalonia.Controls;
using Avalonia.VisualTree;
using HIS.Portal.Shared;

namespace HIS.Portal.Host.Diagnostics;

public static class PortalFontProbeBridge
{
    public static string InspectHostProbes(Window window)
    {
        var texts = window.GetVisualDescendants().OfType<TextBlock>().ToList();
        var h1 = texts.FirstOrDefault(t => t.Classes.Contains("H1Large"));
        var date = texts.FirstOrDefault(t => t.Name == "HeaderDateText") ?? texts.FirstOrDefault(t => t.Text?.Contains("-") == true);
        var ctrl = texts.FirstOrDefault(t => t.Text == "Ctrl");
        var clock = texts.FirstOrDefault(t => t.Name == "HeaderClockText") ?? texts.FirstOrDefault(t => t.Text == "05:00");
        var controls = new List<(string, Control)>();
        if (h1 is not null) controls.Add(("H1Large", h1));
        if (date is not null) controls.Add(("HeaderDateText", date));
        if (ctrl is not null) controls.Add(("ShortcutCtrl", ctrl));
        if (clock is not null) controls.Add(("HeaderClockText", clock));
        return JsonSerializer.Serialize(PortalFontProbe.Inspect(window, controls.ToArray()), new JsonSerializerOptions { WriteIndented = true, NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowNamedFloatingPointLiterals });
    }
}
